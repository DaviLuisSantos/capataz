using System.Net;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class GeminiBatchToolsTests
{
    private sealed class Handler(string name, object args, bool failFirst = false) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public string? Result { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;
            var declarations = root.GetProperty("tools")[0].GetProperty("functionDeclarations").EnumerateArray()
                .Select(tool => tool.GetProperty("name").GetString()).ToArray();
            Assert.Contains(name, declarations);
            if (failFirst && Requests == 1)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };

            var contents = root.GetProperty("contents");
            object part = new { functionCall = new { name, args } };
            if (contents.GetArrayLength() > 1)
            {
                var parts = contents[contents.GetArrayLength() - 1].GetProperty("parts");
                Result = Assert.Single(parts.EnumerateArray()).GetProperty("functionResponse").GetProperty("response")
                    .GetProperty("result").GetString();
                part = new { text = "done" };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    candidates = new[] { new { content = new { parts = new[] { part } } } },
                    usageMetadata = new { promptTokenCount = 12, candidatesTokenCount = 5 }
                }))
            };
        }
    }

    private static async Task<WorkerResult> Run(string root, Handler handler, int budget = 0, bool chat = false)
    {
        using var http = new HttpClient(handler);
        var options = new GeminiOptions { Enabled = true, MaxApiRequestsPerRun = budget };
        var worker = new GeminiWorker(Options.Create(new CapatazOptions { Gemini = options }), http, environment: _ => "key");
        return await worker.RunAsync(root, "task", TimeSpan.FromSeconds(30), _ => ValueTask.CompletedTask,
            CancellationToken.None, new WorkerSettings(ChatMode: chat));
    }

    [Fact]
    public async Task Chat_reads_ranges_and_rejects_traversal_in_one_call()
    {
        using var dir = new TempDir("gemini-reads");
        var root = Directory.CreateDirectory(Path.Combine(dir.Path, "work")).FullName;
        File.WriteAllText(Path.Combine(dir.Path, "outside"), "secret");
        File.WriteAllText(Path.Combine(root, "a"), "skip\nalpha\nskip");
        File.WriteAllText(Path.Combine(root, "b"), "beta");
        var handler = new Handler("read_files", new { files = new object[]
        {
            new { path = "a", start_line = 2, end_line = 2 }, new { path = "../outside" }, new { path = "b" }
        } });

        var result = await Run(root, handler, chat: true);

        Assert.Equal(2, handler.Requests);
        Assert.Equal("done", result.FinalMessage);
        Assert.Contains("2: alpha", handler.Result);
        Assert.Contains("1: beta", handler.Result);
        Assert.Contains("outside the working directory", handler.Result);
        Assert.DoesNotContain("secret", handler.Result);
        Assert.DoesNotContain("skip", handler.Result);
    }

    [Fact]
    public async Task Edits_continue_in_order_after_missing_text()
    {
        using var dir = new TempDir("gemini-edits");
        var first = Path.Combine(dir.Path, "a");
        var second = Path.Combine(dir.Path, "b");
        File.WriteAllText(first, "one");
        File.WriteAllText(second, "two");
        var handler = new Handler("edit_files", new { edits = new[]
        {
            new { path = "a", old_text = "one", new_text = "three" },
            new { path = "b", old_text = "missing", new_text = "bad" },
            new { path = "b", old_text = "two", new_text = "four" },
            new { path = "a", old_text = "three", new_text = "five" }
        } });

        await Run(dir.Path, handler);

        Assert.Equal("five", File.ReadAllText(first));
        Assert.Equal("four", File.ReadAllText(second));
        Assert.Equal(["\"a\": Edited a.", "\"b\": old_text not found in file.", "\"b\": Edited b.", "\"a\": Edited a."],
            handler.Result!.Split(Environment.NewLine));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task Budget_counts_http_attempts_and_keeps_usage(bool failFirst, int budget)
    {
        using var dir = new TempDir("gemini-budget");
        var handler = new Handler("read_files", new { files = new[] { new { path = "a" } } }, failFirst);
        var result = await Run(dir.Path, handler, budget);

        Assert.True(result.StepLimitHit);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"{WorkerFailures.MaxSteps}: gemini API request budget ({budget}) reached", result.FailureReason);
        Assert.Equal(budget, handler.Requests);
        Assert.Equal(budget, result.ApiCalls!.Requests);
        Assert.Equal(budget - 1, result.ApiCalls.Retries);
        Assert.Equal(12, result.Tokens!.InputTokens);
        Assert.Equal(5, result.Tokens.OutputTokens);
    }

    [Theory]
    [InlineData("read_files", 10)]
    [InlineData("edit_files", 20)]
    public async Task Oversized_batches_are_rejected_before_processing(string name, int limit)
    {
        using var dir = new TempDir("gemini-limit");
        var path = Path.Combine(dir.Path, "a");
        File.WriteAllText(path, "original");
        var items = Enumerable.Repeat(new { path = "a", old_text = "original", new_text = "changed" }, limit + 1);
        var field = name == "read_files" ? "files" : "edits";
        var handler = new Handler(name, new Dictionary<string, object> { [field] = items });

        await Run(dir.Path, handler);

        Assert.Equal($"Tool error: {field} must be an array of 1 to {limit} items.", handler.Result);
        Assert.Equal("original", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("edit_file")]
    [InlineData("write_file")]
    public async Task A_file_in_another_encoding_is_refused_and_not_damaged(string tool)
    {
        using var dir = new TempDir("gemini-ansi");
        var path = Path.Combine(dir.Path, "a.pas");
        byte[] ansi = [.. "// Op"u8, 0xE7, 0xE3, .. "o x = 1"u8];
        File.WriteAllBytes(path, ansi);
        var handler = new Handler(tool, new { path = "a.pas", old_text = "x = 1", new_text = "x = 2", content = "x = 2" });

        await Run(dir.Path, handler);

        Assert.Equal(ansi, File.ReadAllBytes(path));
        Assert.StartsWith("Tool error:", handler.Result);
        Assert.Contains("not UTF-8", handler.Result);
    }

    [Theory]
    [InlineData("edit_file", false)]
    [InlineData("edit_file", true)]
    [InlineData("write_file", false)]
    [InlineData("write_file", true)]
    public async Task A_file_keeps_the_byte_order_mark_it_had(string tool, bool marked)
    {
        using var dir = new TempDir("gemini-bom");
        var path = Path.Combine(dir.Path, "a");
        byte[] mark = marked ? [0xEF, 0xBB, 0xBF] : [];
        File.WriteAllBytes(path, [.. mark, .. "one"u8]);

        await Run(dir.Path, new Handler(tool, new { path = "a", old_text = "one", new_text = "two", content = "two" }));

        Assert.Equal([.. mark, .. "two"u8], File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Combined_read_output_is_bounded()
    {
        using var dir = new TempDir("gemini-cap");
        File.WriteAllText(Path.Combine(dir.Path, "a"), new string('x', 50000));
        var handler = new Handler("read_files", new { files = Enumerable.Repeat(new { path = "a" }, 2) });
        await Run(dir.Path, handler);
        Assert.Equal(48000, handler.Result!.Length);
    }
}
