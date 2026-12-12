using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class GeminiWorkerProgressTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("capataz-gemini-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class Script(params (string Tool, object Args)[][] turns) : HttpMessageHandler
    {
        private int _turn;

        /// <summary>The body of every request: the second one carries the results of the first turn's tools.</summary>
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(await request.Content!.ReadAsStringAsync(ct));
            var parts = _turn < turns.Length
                ? turns[_turn++].Select(c => (object)new { functionCall = new { name = c.Tool, args = c.Args } }).ToArray()
                : [new { text = "done" }];
            var body = JsonSerializer.Serialize(new { candidates = new[] { new { content = new { parts } } } });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }

    private async Task<List<string>> RunAsync(Script script)
    {
        var lines = new List<string>();
        var worker = new GeminiWorker(
            Options.Create(new CapatazOptions { Gemini = new GeminiOptions { Enabled = true } }),
            new HttpClient(script), environment: _ => "key");
        var result = await worker.RunAsync(_dir, "go", TimeSpan.FromSeconds(30), line =>
        {
            lines.Add(line.Text);
            return ValueTask.CompletedTask;
        }, CancellationToken.None);
        Assert.Equal(0, result.ExitCode);
        return lines;
    }

    /// <summary>Feeds the lines to the detector the way TaskOrchestrator and RepairEngine do.</summary>
    private static string? Stuck(IEnumerable<string> lines)
    {
        var detector = new StuckDetector();
        var parser = new WorkerActivityParser();
        foreach (var line in lines)
        {
            if (parser.Feed(line) is { } activity)
                detector.FeedActivity(activity);
            else if (!line.TrimStart().StartsWith('{'))
                detector.FeedLine(line);
        }
        return detector.TriggeredReason;
    }

    [Fact]
    public async Task Different_edits_of_one_file_are_not_a_loop()
    {
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "one two three four");
        (string, object) Edit(string from) => ("edit_file", new { path = "a.txt", old_text = from, new_text = from + "!" });

        var lines = await RunAsync(new Script([Edit("one"), Edit("two"), Edit("three"), Edit("four")]));

        Assert.Null(Stuck(lines));
    }

    [Fact]
    public async Task Searches_with_different_patterns_or_line_ranges_are_not_a_loop()
    {
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "1\n2\n3\n4\n");
        (string, object) List(string pattern) => ("list_files", new { path = ".", pattern });
        (string, object) Read(int line) => ("read_file", new { path = "a.txt", start_line = line, end_line = line });

        var lines = await RunAsync(new Script(
            [List("*.a"), List("*.b"), List("*.c"), List("*.d")],
            [Read(1), Read(2), Read(3), Read(4)]));

        Assert.Null(Stuck(lines));
    }

    [Fact]
    public async Task The_same_call_repeated_is_still_a_loop()
    {
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "x");
        (string, object) read = ("read_file", new { path = "a.txt" });

        var lines = await RunAsync(new Script([read, read, read, read]));

        Assert.Equal("repeated tool 'read_file' on 'a.txt' 4 times", Stuck(lines));
    }

    [Fact]
    public async Task Progress_lines_do_not_carry_file_contents()
    {
        var secret = new string('z', 5000);

        var lines = await RunAsync(new Script([("write_file", new { path = "a.txt", content = secret })]));

        Assert.DoesNotContain(lines, l => l.Contains("zzzz"));
    }

    [Fact]
    public async Task List_files_says_when_it_cut_the_list_and_skips_build_folders()
    {
        foreach (var folder in new[] { "bin", "obj", "node_modules" })
        {
            Directory.CreateDirectory(Path.Combine(_dir, folder));
            File.WriteAllText(Path.Combine(_dir, folder, "junk.txt"), "");
        }
        for (var i = 0; i < 205; i++)
            File.WriteAllText(Path.Combine(_dir, $"f{i:000}.txt"), "");
        var script = new Script([("list_files", new { })]);

        await RunAsync(script);

        var results = script.Requests[1];
        Assert.DoesNotContain("junk.txt", results);
        Assert.Contains("truncated: 200 of 205 files", results);
    }
}
