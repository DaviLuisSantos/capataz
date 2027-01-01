using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>A free model that repeats itself gives its turn to the next one, under the same watch a job has.</summary>
public sealed class LoopSwitchTests
{
    /// <summary>Stops the run as the orchestrator does.</summary>
    private sealed class Watch : IDisposable
    {
        private readonly WorkerActivityParser _activities = new(completedOnly: true);
        private readonly CancellationTokenSource _stop = new();
        public StuckDetector Detector { get; } = new();
        public CancellationToken Token => _stop.Token;

        public ValueTask OnLine(OutputLine line)
        {
            Detector.Observe(line);
            if (line.Stream == OutputStream.StdOut && _activities.Feed(line.Text) is { } activity && Detector.FeedActivity(activity) is not null)
                _stop.Cancel();
            return ValueTask.CompletedTask;
        }

        public void Dispose() => _stop.Dispose();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Free_http_goes_on_with_the_next_model(int period)
    {
        using var dir = new TempDir("capataz-loop-http");
        using var watch = new Watch();
        var api = new LoopingApi(period, loops: m => m == "a/first:free");

        var result = await FreeHttp(api).RunAsync(dir.Path, "Create done.txt", TimeSpan.FromSeconds(30), watch.OnLine, watch.Token);

        Assert.Null(watch.Detector.TriggeredReason);
        Assert.Equal((0, "done"), (result.ExitCode, result.FinalMessage));
        Assert.Equal(3 * period, api.Models.Count(m => m == "a/first:free"));
        Assert.Contains("kept repeating", api.Bodies[^1]);
        Assert.True(File.Exists(Path.Combine(dir.Path, "done.txt")));
    }

    [Fact]
    public async Task When_every_model_loops_the_run_ends_as_stuck()
    {
        using var dir = new TempDir("capataz-loop-all");
        using var watch = new Watch();
        var api = new LoopingApi(1, loops: _ => true);

        var result = await FreeHttp(api).RunAsync(dir.Path, "Create done.txt", TimeSpan.FromSeconds(30), watch.OnLine, watch.Token);

        Assert.True(result.LoopDetected);
        Assert.StartsWith(WorkerFailures.Stuck, result.FailureReason);
        Assert.Equal(6, api.Models.Count);
    }

    [Fact]
    public async Task Gemini_goes_on_with_the_next_model()
    {
        using var dir = new TempDir("capataz-loop-gemini");
        using var watch = new Watch();
        var asked = new List<string>();
        using var http = new HttpClient(new Handler(async request =>
        {
            var flash = request.RequestUri!.AbsolutePath.Contains("flash", StringComparison.Ordinal);
            asked.Add(flash ? "flash" : "hydrogen");
            var body = await request.Content!.ReadAsStringAsync();
            // Four identical calls in the answer that loops: the ones after the limit must be answered, not run.
            var read = """{"functionCall":{"name":"read_file","args":{"path":"missing.txt"}}}""";
            var part = !flash ? string.Join(',', Enumerable.Repeat(read, 4))
                : body.Contains("kept repeating", StringComparison.Ordinal) ? """{"text":"done"}""" : """{"text":"not told"}""";
            return (HttpStatusCode.OK, $$$"""{"candidates":[{"content":{"parts":[{{{part}}}]}}]}""");
        }));
        var worker = new GeminiWorker(Options.Create(new CapatazOptions
        {
            Gemini = new GeminiOptions { Enabled = true, Model = "gemini-4-hydrogen", RotationModels = ["gemini-3.5-flash"] },
        }), http, environment: _ => "key");

        var result = await worker.RunAsync(dir.Path, "Edit", TimeSpan.FromSeconds(30), watch.OnLine, watch.Token);

        Assert.Null(watch.Detector.TriggeredReason);
        Assert.Equal("done", result.FinalMessage);
        Assert.Equal(["hydrogen", "flash"], asked);
    }

    private static FreeHttpWorker FreeHttp(HttpMessageHandler api)
    {
        var options = new CapatazOptions
        {
            FreeHttp = new FreeHttpOptions { Enabled = true, Models = ["openrouter/a/first:free", "openrouter/b/second:free"] },
        };
        options.OpenRouter.Enabled = true;
        return new FreeHttpWorker(options, TimeProvider.System, Build.FreeQuotaTracker(Options.Create(options), null, TimeProvider.System),
            new NoQuarantine(), _ => "key", new HttpClient(api));
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<(HttpStatusCode, string)>> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = await answer(request);
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }

    /// <summary>A model that loops reads the same <c>period</c> missing files again and again; another writes a file and ends.</summary>
    private sealed class LoopingApi(int period, Func<string, bool> loops) : HttpMessageHandler
    {
        private bool _wrote;
        public List<string> Bodies { get; } = [];
        public List<string> Models { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var model = JsonDocument.Parse(body).RootElement.GetProperty("model").GetString()!;
            Bodies.Add(body);
            Models.Add(model);
            object delta;
            if (loops(model))
                delta = Call("read_file", new { path = $"missing-{Models.Count % period}.txt" });
            else if (!_wrote)
                (_wrote, delta) = (true, Call("write_file", new { path = "done.txt", content = "x" }));
            else
                delta = new { content = "done" };
            var text = $"data: {JsonSerializer.Serialize(new { choices = new[] { new { delta } } })}\n\ndata: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/event-stream") };
        }

        private object Call(string name, object arguments) => new
        {
            tool_calls = new[] { new { index = 0, id = $"c{Models.Count}", function = new { name, arguments = JsonSerializer.Serialize(arguments) } } },
        };
    }

    private sealed class NoQuarantine : IModelQuarantine
    {
        public bool IsQuarantined(string provider, string model, DateTimeOffset now) => false;
        public void Quarantine(string provider, string model, TimeSpan duration, string reason, DateTimeOffset now) { }
        public void Clear(string provider, string model) { }
    }
}
