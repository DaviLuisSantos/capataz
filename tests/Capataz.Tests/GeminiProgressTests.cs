using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>Issue #50: the Gemini worker's progress must reach the stuck detector as structured tool calls.</summary>
public class GeminiProgressTests
{
    private static JsonElement Args(object args) => JsonSerializer.SerializeToElement(args);

    private static WorkerActivity Activity(WorkerActivityParser parser, string tool, object args) =>
        parser.Feed(GeminiWorker.ProgressLine(tool, Args(args)))
        ?? throw new InvalidOperationException("the progress line was not read as a tool call");

    [Fact]
    public void Three_different_edits_of_one_file_are_progress_not_a_loop()
    {
        var parser = new WorkerActivityParser();
        var detector = new StuckDetector(new StuckDetectionOptions { RepeatToolThreshold = 3 });

        for (var i = 0; i < 3; i++)
        {
            var activity = Activity(parser, "edit_file", new { path = "src/A.cs", old_text = $"old {i}", new_text = $"new {i}" });
            Assert.Equal("src/A.cs", activity.Target);
            Assert.Null(detector.FeedActivity(activity));
        }
        Assert.Null(detector.TriggeredReason);
    }

    [Fact]
    public void Reads_of_different_lines_and_listings_with_different_patterns_are_progress()
    {
        var parser = new WorkerActivityParser();
        var detector = new StuckDetector(new StuckDetectionOptions { RepeatToolThreshold = 3 });

        for (var i = 0; i < 3; i++)
            Assert.Null(detector.FeedActivity(Activity(parser, "read_file", new { path = "src/A.cs", start_line = i * 100 + 1, end_line = i * 100 + 100 })));
        foreach (var pattern in new[] { "*.cs", "*.json", "*.md" })
            Assert.Null(detector.FeedActivity(Activity(parser, "list_files", new { path = "tests", pattern })));
    }

    [Fact]
    public void Identical_calls_are_still_a_loop_at_the_repeat_threshold()
    {
        var parser = new WorkerActivityParser();
        var options = new StuckDetectionOptions();
        var detector = new StuckDetector(options);
        var args = new { path = "src/A.cs", old_text = "x", new_text = "y" };

        for (var i = 1; i < options.RepeatToolThreshold; i++)
            Assert.Null(detector.FeedActivity(Activity(parser, "edit_file", args)));
        var reason = detector.FeedActivity(Activity(parser, "edit_file", args));

        Assert.NotNull(reason);
        Assert.Contains("edit_file", reason);
        Assert.Contains("src/A.cs", reason);
    }

    [Fact]
    public void The_progress_line_carries_no_file_contents()
    {
        var content = new string('z', 5000);
        var line = GeminiWorker.ProgressLine("write_file", Args(new { path = "big.txt", content }));

        Assert.DoesNotContain("zzzz", line);
        Assert.True(line.Length < 400);
    }

    [Fact]
    public void List_files_says_when_it_cut_the_list_and_skips_build_output()
    {
        using var dir = new TempDir("capataz-gemini-list");
        Directory.CreateDirectory(Path.Combine(dir.Path, "src"));
        for (var i = 0; i < GeminiWorker.MaxListedFiles + 47; i++)
            File.WriteAllText(Path.Combine(dir.Path, "src", $"f{i:D3}.cs"), "");
        foreach (var ignored in new[] { "bin", "obj", "node_modules" })
        {
            Directory.CreateDirectory(Path.Combine(dir.Path, "lib", ignored));
            File.WriteAllText(Path.Combine(dir.Path, "lib", ignored, "noise.dll"), "");
        }
        File.WriteAllText(Path.Combine(dir.Path, "lib", "real.cs"), "");

        var all = GeminiWorker.ListFilesTool(dir.Path, Args(new { }));
        Assert.Contains("truncated", all);
        Assert.Equal(GeminiWorker.MaxListedFiles + 1, all.Split('\n').Length);

        var lib = GeminiWorker.ListFilesTool(dir.Path, Args(new { path = "lib" }));
        Assert.Equal(Path.Combine("lib", "real.cs"), lib);
        Assert.DoesNotContain("truncated", lib);
    }

    [Fact]
    public void A_refused_permission_says_what_was_refused()
    {
        var @params = Args(new
        {
            options = new[] { new { optionId = "no", kind = "reject_once" } },
            toolCall = new { title = "ReadFile", locations = new[] { new { path = @"C:\Users\x\AppData\Local\Capataz\health.json" } } },
        });

        var reason = AcpWorker.DescribeDenial(@params, readOnly: false);

        Assert.Contains("ReadFile", reason);
        Assert.Contains("health.json", reason);
        Assert.StartsWith(WorkerFailures.Denied, $"{WorkerFailures.Denied}: {reason}");
    }

    [Theory]
    [InlineData("STATUS: no_change - it was a question", "it was a question")]
    [InlineData("**STATUS: no change** - already done", "already done")]
    [InlineData("STATUS: no-changes", "the worker did not say why")]
    public void A_no_change_line_says_why(string line, string why)
    {
        var report = WorkerStatus.Parse("The answer.\n\n" + line);

        Assert.Equal(new WorkerReport("The answer.", null, why), report);
    }

    [Theory]
    [InlineData("Added one; two were there.\n\nSTATUS: done_outside - added one movie", "Added one; two were there.")]
    [InlineData("**STATUS: done outside - added one movie**", "added one movie")] // the line alone is the whole report
    public void A_done_outside_line_says_what_was_done(string text, string message) =>
        Assert.Equal(new WorkerReport(message, null, "added one movie", DoneOutside: true), WorkerStatus.Parse(text));

    [Fact]
    public async Task A_streamed_answer_reports_each_piece_of_text_and_comes_back_as_one_body()
    {
        const string sse =
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"thinking\",\"thought\":true}]}}]}\n\n" +
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Hel\"}]}}]}\n\n" +
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"lo\"}]}}],\"usageMetadata\":{\"promptTokenCount\":7,\"candidatesTokenCount\":2}}\n\n";
        using var response = new HttpResponseMessage { Content = new StringContent(sse) };
        var deltas = new AnswerDeltaParser();
        var shown = new System.Text.StringBuilder();

        var body = await GeminiWorker.ReadStreamAsync(response, line =>
        {
            shown.Append(deltas.Feed(line.Text));
            return ValueTask.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal("Hello", shown.ToString());
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(3, doc.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts").GetArrayLength());
        Assert.Equal(7, doc.RootElement.GetProperty("usageMetadata").GetProperty("promptTokenCount").GetInt32());
    }
}
