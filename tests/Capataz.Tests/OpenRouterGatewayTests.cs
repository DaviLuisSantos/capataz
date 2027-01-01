using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Contracts;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>What the gateway does with a free model that freezes, a host that keeps failing and a model that answers for another.</summary>
public sealed class OpenRouterGatewayTests : IDisposable
{
    private const string Asked = "a/b:free";
    private readonly ManualTimers _clock = new();
    private readonly List<JsonElement> _sent = [];
    private readonly HttpClient _client = new();
    private Func<HttpResponseMessage> _answer = () => Json(HttpStatusCode.OK, "{}");

    public void Dispose() => _client.Dispose();

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Stream(Pipe pipe)
    {
        var content = new StreamContent(pipe.Reader.AsStream());
        content.Headers.ContentType = new("text/event-stream");
        return new(HttpStatusCode.OK) { Content = content };
    }

    private static Task WriteAsync(Pipe pipe, string text) => pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask();

    private static string Chunk(string delta) =>
        $$"""data: {"model":"a/b:free","provider":"Chutes","choices":[{"delta":{{delta}}}]}""" + "\n\n";

    private OpenRouterGateway Gateway(IFreeQuotaTracker? quota = null, Action<OpenRouterOptions>? configure = null) =>
        Build.OpenRouterGateway(quota ?? Build.FreeQuotaTracker(Options.Create(new CapatazOptions()), null, _clock), _clock,
            new HttpClient(new Upstream(this)), configure: configure);

    private Task<HttpResponseMessage> AskAsync(OpenRouterGateway.Lane lane) => _client.SendAsync(
        new HttpRequestMessage(HttpMethod.Post, lane.BaseUrl + "/chat/completions")
        {
            Content = new StringContent($$"""{"model":"{{Asked}}","stream":true}""", Encoding.UTF8, "application/json"),
        }, HttpCompletionOption.ResponseHeadersRead);

    private sealed class Upstream(OpenRouterGatewayTests owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            owner._sent.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone());
            return owner._answer();
        }
    }

    /// <summary>Moves the clock until the task ends: the limit is set again at a moment the test does not see.</summary>
    private async Task<T> AdvanceUntilAsync<T>(Task<T> task)
    {
        for (var i = 0; !task.IsCompleted && i < 300; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            await Task.WhenAny(task, Task.Delay(5));
        }
        return await task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Sse_stream_with_only_keepalive_comments_aborts_after_inter_token_timeout()
    {
        var pipe = new Pipe();
        _answer = () => Stream(pipe);
        using var gateway = Gateway();
        using var lane = gateway.Open(_ => ValueTask.CompletedTask)!;
        await WriteAsync(pipe, ": OPENROUTER PROCESSING\n\n" + Chunk("""{"role":"assistant","content":""}"""));

        using var response = await AdvanceUntilAsync(AskAsync(lane));

        // Nothing had been said yet, so it is a status the CLI does not retry.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("service unavailable: a/b:free sent nothing for 30s", body);
        Assert.Contains("capataz_abort", body);
    }

    [Fact]
    public async Task Sse_stream_sending_real_data_chunks_resets_watchdog()
    {
        var pipe = new Pipe();
        _answer = () => Stream(pipe);
        using var gateway = Gateway();
        using var lane = gateway.Open(_ => ValueTask.CompletedTask)!;
        await WriteAsync(pipe, Chunk("""{"reasoning":"hmm"}"""));
        using var response = await AskAsync(lane);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());

        async Task<string> NextAsync()
        {
            string? line;
            do line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            while (line == "");
            return line!;
        }

        Assert.Contains("hmm", await NextAsync());
        // 45 s in all, never 18 of them in silence.
        for (var i = 0; i < 3; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(15));
            await WriteAsync(pipe, Chunk($$"""{"reasoning":"step {{i}}"}"""));
            Assert.Contains($"step {i}", await NextAsync());
        }

        await WriteAsync(pipe, ": OPENROUTER PROCESSING\n\n");
        var rest = await AdvanceUntilAsync(reader.ReadToEndAsync());
        Assert.Contains("stopped answering for 18s", rest);
        Assert.DoesNotContain("[DONE]", rest);
    }

    [Fact]
    public async Task Gateway_injects_provider_routing_and_ignores_quarantined_subprovider()
    {
        _answer = () => Json(HttpStatusCode.TooManyRequests,
            """{"error":{"code":429,"message":"slow down","metadata":{"provider_name":"Google AI Studio"}}}""");
        // The tracker would hold the second call back for its cooldown.
        using var gateway = Gateway(new OpenQuota());
        using var lane = gateway.Open(_ => ValueTask.CompletedTask)!;

        (await AskAsync(lane)).Dispose();
        (await AskAsync(lane)).Dispose();
        _answer = () => Json(HttpStatusCode.NotFound, """{"error":{"message":"No endpoints found"}}""");
        using var alone = await AskAsync(lane);

        Assert.Equal("throughput", _sent[0].GetProperty("provider").GetProperty("sort").GetString());
        Assert.False(_sent[1].GetProperty("provider").TryGetProperty("ignore", out _));
        Assert.Equal("google-ai-studio", Assert.Single(_sent[2].GetProperty("provider").GetProperty("ignore").EnumerateArray()).GetString());
        // It was the only host of the model: the same request goes again with it.
        Assert.Equal(4, _sent.Count);
        Assert.False(_sent[3].TryGetProperty("provider", out _));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, alone.StatusCode);
        Assert.Contains("no endpoints found", await alone.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_daily_429_under_the_job_control_marks_the_model_and_leaves_the_pause_to_the_worker()
    {
        using var dir = new TempDir("gateway-daily");
        _answer = () => Json(HttpStatusCode.TooManyRequests,
            """{"error":{"code":429,"message":"Rate limit exceeded: free-models-per-day"}}""");
        var quota = Build.FreeQuotaTracker(Options.Create(new CapatazOptions()), null, _clock);
        using var gateway = Gateway(quota);
        using var job = new FreeCallScope(dir.Path, Guid.NewGuid().ToString("N"), new FreeCallOptions { Enabled = true }, _clock, _ => { });
        using var context = job.Enter();
        using var lane = gateway.Open(_ => ValueTask.CompletedTask)!;

        using var response = await AskAsync(lane);

        // A status the CLI does not retry.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var snapshot = quota.GetSnapshot("openrouter", Asked);
        Assert.True(snapshot.DailyExhausted);
        Assert.Equal(1, snapshot.UsedRequestsToday);
        Assert.Equal(snapshot.ResetsAt, lane.Limits.Nearest!.RetryAt);
        Assert.False(lane.Capped);
        Assert.False(job.Paused);
    }

    [Fact]
    public async Task Fallback_answer_counts_for_the_model_that_answered()
    {
        _answer = () => Json(HttpStatusCode.OK, """{"model":"c/d:free","choices":[]}""");
        var quota = new OpenQuota();
        using var gateway = Gateway(quota, o => o.FallbackModels = ["c/d:free", "paid/model"]);
        using var lane = gateway.Open(_ => ValueTask.CompletedTask)!;

        using var response = await AskAsync(lane);

        Assert.Equal([Asked, "c/d:free"], _sent[0].GetProperty("models").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal(["c/d:free"], quota.Counted);
        Assert.Equal([Asked], quota.GivenBack);
    }

    private sealed class OpenQuota : IFreeQuotaTracker
    {
        public FreeQuotaGateResult CanAccept(string provider, string? model = null, long estimatedInputTokens = 0) => new(true, null, null);
        public List<string?> Counted { get; } = [];
        public List<string> GivenBack { get; } = [];
        public void RecordAttempt(string provider, string? model, long inputTokens, bool rateLimited, bool dailyExhausted, int? cooldownSeconds = null) =>
            Counted.Add(model);
        public void ReleaseUnsent(string provider, string model) => GivenBack.Add(model);
        public void SyncProviderDailyUsage(string provider, int usedRequestsToday, int? dailyLimit = null) { }
        public FreeQuotaSnapshot GetSnapshot(string provider, string? model = null) => throw new NotSupportedException();
        public IReadOnlyList<FreeQuotaSnapshot> GetAllSnapshots() => [];
    }
}

public class ModelQuarantineTests
{
    [Fact]
    public void FileModelQuarantine_persists_and_expires_entries()
    {
        using var dir = new TempDir("capataz-quarantine");
        var file = Path.Combine(dir.Path, "model-quarantine.json");
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        new FileModelQuarantine(file).Quarantine("openrouter", "meta/muse:free", TimeSpan.FromHours(24), "model_not_found", now);

        var restarted = new FileModelQuarantine(file);

        Assert.True(restarted.IsQuarantined("OpenRouter", "Meta/Muse:free", now.AddHours(23)));
        Assert.False(restarted.IsQuarantined("openrouter", "meta/muse:free", now.AddHours(25)));
        Assert.False(restarted.IsQuarantined("opencode", "meta/muse:free", now));
        restarted.Clear("openrouter", "meta/muse:free");
        Assert.False(new FileModelQuarantine(file).IsQuarantined("openrouter", "meta/muse:free", now));
    }
}
