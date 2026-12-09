using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class McpConcurrencyTests
{
    [Fact]
    public async Task Ping_is_answered_while_a_slow_tool_is_still_running()
    {
        var releaseTool = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncHandler(async req =>
        {
            if (req.RequestUri!.AbsolutePath == "/jobs/job-1")
            {
                await releaseTool.Task;
                return Json(JsonSerializer.Serialize(FakeCapatazHandler.Job("job-1", JobStatus.Completed), CapatazJson.Options));
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), handler);
        var input = new GatedReader(
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"capataz_get_job","arguments":{"jobId":"job-1"}}}""",
            """{"jsonrpc":"2.0","id":2,"method":"ping"}""");
        var output = new CapturingWriter();
        var server = new McpServer(client, input, output);

        var run = server.RunAsync();

        await WaitForAsync(() => output.Lines.Any(l => IdOf(l) == 2));
        Assert.DoesNotContain(output.Lines, l => IdOf(l) == 1);
        Assert.False(run.IsCompleted);

        releaseTool.SetResult();
        await WaitForAsync(() => output.Lines.Any(l => IdOf(l) == 1));
        input.End();
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, output.Lines.Count);
    }

    [Fact]
    public async Task Responses_of_concurrent_tools_are_written_as_whole_lines()
    {
        var handler = new AsyncHandler(async req =>
        {
            await Task.Delay(20);
            return req.RequestUri!.AbsolutePath == "/ui/workers"
                ? Json("""[{"name":"dsh","healthy":true}]""")
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), handler);
        var lines = Enumerable.Range(1, 20)
            .Select(i => $$$$"""{"jsonrpc":"2.0","id":{{{{i}}}},"method":"tools/call","params":{"name":"capataz_workers","arguments":{}}}""")
            .ToArray();
        var input = new GatedReader(lines);
        var output = new CapturingWriter();
        var server = new McpServer(client, input, output);

        var run = server.RunAsync();
        await WaitForAsync(() => output.Lines.Count == 20);
        input.End();
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(Enumerable.Range(1, 20), output.Lines.Select(IdOf).Order());
        foreach (var line in output.Lines)
        {
            using var doc = JsonDocument.Parse(line); // a torn line would not parse
            Assert.Contains("dsh", doc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
        }
    }

    private static int IdOf(string line)
    {
        using var doc = JsonDocument.Parse(line);
        return doc.RootElement.GetProperty("id").GetInt32();
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the MCP output.");
            await Task.Delay(10);
        }
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class AsyncHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => fn(request);
    }

    /// <summary>Hands out its lines, then keeps the stream open (like a client waiting for answers) until <see cref="End"/>.</summary>
    private sealed class GatedReader(params string[] lines) : TextReader
    {
        private readonly Queue<string> _lines = new(lines);
        private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void End() => _end.TrySetResult();

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            if (_lines.TryDequeue(out var line))
                return line;
            await _end.Task.WaitAsync(cancellationToken);
            return null;
        }
    }

    private sealed class CapturingWriter : TextWriter
    {
        private readonly object _gate = new();
        private readonly List<string> _lines = [];

        public override Encoding Encoding => Encoding.UTF8;

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_gate) return [.. _lines];
            }
        }

        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            lock (_gate) _lines.Add(buffer.ToString());
            return Task.CompletedTask;
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
