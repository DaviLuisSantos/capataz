using Capataz.Tests.Support;
using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>FF-T04: <see cref="IFreeQuotaTracker"/> integration into <see cref="OpenRouterClient"/> and <see cref="GeminiClient"/>.</summary>
public class FreeQuotaClientIntegrationTests
{
    [Fact]
    public async Task Economy_stops_before_the_second_router_model_on_429()
    {
        using var dir = new TempDir("economy-router");
        var tracker = Tracker();
        var sent = new List<string>();
        var client = OpenRouterClient(_ => Json(HttpStatusCode.TooManyRequests,
            new { error = new { message = "rate limited" } }), tracker, sent);
        using var session = new FreeCallScope(dir.Path, Guid.NewGuid().ToString("N"),
            new FreeCallOptions { Enabled = true }, TimeProvider.System, _ => { });
        using var context = session.Enter();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.ChatAsync("hi", null, TimeSpan.FromSeconds(30), session.Token));
        Assert.Equal([First], sent);
        Assert.Equal(1, tracker.GetSnapshot("openrouter").UsedRequestsToday);
        Assert.NotNull(session.Previous!.ResumeAt);
    }

    [Fact]
    public async Task Economy_stops_gemini_before_search_retry_or_failover()
    {
        using var dir = new TempDir("economy-gemini");
        var tracker = Tracker();
        var handler = new StubHandler((_, _) => Task.FromResult(Json(HttpStatusCode.TooManyRequests,
            new { error = new { message = "rate limited", details = new[] { new { retryDelay = "180s" } } } })));
        var settings = new CapatazOptions
        {
            Gemini = new GeminiOptions { Enabled = true, FreeTierOnly = true, Model = "gemini-4-hydrogen" }
        };
        var client = Build.GeminiClient(Options.Create(settings), new HttpClient(handler), null, _ => "test-key", tracker);
        using var session = new FreeCallScope(dir.Path, Guid.NewGuid().ToString("N"),
            new FreeCallOptions { Enabled = true }, TimeProvider.System, _ => { });
        using var context = session.Enter();
        var now = DateTimeOffset.UtcNow;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.GenerateAsync("hi", null, TimeSpan.FromSeconds(5), session.Token, googleSearch: true));
        Assert.Equal(1, handler.Calls);
        Assert.True(session.Previous!.ResumeAt >= now.AddSeconds(180));
        Assert.Equal(1, tracker.GetSnapshot("gemini", "gemini-4-hydrogen").UsedRequestsToday);
    }

    private const string First = "vendor/first:free";
    private const string Second = "vendor/second:free";

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return send(request, cancellationToken);
        }
    }

    private static FreeQuotaTracker Tracker(Action<CapatazOptions>? configure = null)
    {
        var options = new CapatazOptions();
        configure?.Invoke(options);
        return Build.FreeQuotaTracker(Options.Create(options));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object payload) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Answer(string content) => Json(HttpStatusCode.OK, new
    {
        choices = new[] { new { message = new { role = "assistant", content } } },
        usage = new { prompt_tokens = 11, completion_tokens = 7 },
    });

    private static OpenRouterClient OpenRouterClient(
        Func<string, HttpResponseMessage> respond, IFreeQuotaTracker? freeQuota,
        List<string>? sent = null, string[]? models = null)
    {
        var handler = new StubHandler(async (req, _) =>
        {
            using var body = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(CancellationToken.None));
            var model = body.RootElement.GetProperty("model").GetString()!;
            sent?.Add(model);
            return respond(model);
        });
        var options = new CapatazOptions
        {
            OpenRouter = new OpenRouterOptions
            {
                Enabled = true,
                Models = models is null ? [First, Second] : [.. models],
            },
        };
        return Build.OpenRouterClient(Options.Create(options), new HttpClient(handler), null, _ => "test-key", freeQuota);
    }

    [Fact]
    public async Task OpenRouterClient_stops_asking_a_model_whose_daily_limit_was_reached()
    {
        var tracker = Tracker();
        var sent = new List<string>();
        var client = OpenRouterClient(_ => Json(HttpStatusCode.TooManyRequests, new
        {
            error = new { message = "Rate limit exceeded: free-models-per-day. Add 10 credits to unlock 1000 free model requests per day", code = 429 },
        }), tracker, sent);

        var response = await client.ChatAsync("hi", null, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal([First, Second], sent.Take(2));
        Assert.True(response.Exhausted);
        var asked = sent.Count(m => m == First);
        await client.ChatAsync("hi", null, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal(asked, sent.Count(m => m == First));
        var snapshot = tracker.GetSnapshot("openrouter", First);
        Assert.Equal(1, snapshot.UsedRequestsToday);
        Assert.True(snapshot.DailyExhausted);
        Assert.False(tracker.CanAccept("openrouter", Second).Allowed);
    }

    [Fact]
    public async Task OpenRouterClient_fails_over_on_model_429_and_records_both_attempts()
    {
        var tracker = Tracker();
        var sent = new List<string>();
        var client = OpenRouterClient(m => m == First
            ? Json(HttpStatusCode.TooManyRequests, new { error = new { message = "vendor/first:free is temporarily rate-limited upstream", code = 429 } })
            : Answer("second answer"), tracker, sent);

        var response = await client.ChatAsync("hi", null, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal([First, Second], sent);
        Assert.Null(response.Error);
        Assert.Equal("second answer", response.Content);
        Assert.Equal(2, tracker.GetSnapshot("openrouter").UsedRequestsToday);
    }

    [Fact]
    public async Task GeminiClient_respects_FreeQuotaTracker_gate_and_records_tokens_on_success()
    {
        var tracker = Tracker();
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"candidates":[{"content":{"parts":[{"text":"hello"}]}}],"usageMetadata":{"promptTokenCount":10,"candidatesTokenCount":2}}""",
                Encoding.UTF8, "application/json"),
        }));
        var options = new CapatazOptions
        {
            Gemini = new GeminiOptions { Enabled = true, FreeTierOnly = true, Model = "gemini-4-hydrogen" },
        };
        var client = Build.GeminiClient(Options.Create(options), new HttpClient(handler), null, _ => "test-key", tracker);

        var ok = await client.GenerateAsync("hi", null, TimeSpan.FromSeconds(5), CancellationToken.None, model: "gemini-4-hydrogen");
        Assert.Null(ok.Error);
        Assert.Equal("hello", ok.Content);
        Assert.Equal(1, handler.Calls);
        var snapshot = tracker.GetSnapshot("gemini", "gemini-4-hydrogen");
        Assert.Equal(1, snapshot.UsedRequestsToday);
        Assert.Equal(10, snapshot.TokensLastMinute);

        // Exhaust the daily allowance in the tracker; the next call must be gated without any HTTP request.
        for (var i = 1; i < 250; i++)
            tracker.RecordAttempt("gemini", "gemini-4-hydrogen", 0, rateLimited: false, dailyExhausted: false);
        Assert.False(tracker.CanAccept("gemini", "gemini-4-hydrogen").Allowed);

        var gated = await client.GenerateAsync("hi", null, TimeSpan.FromSeconds(5), CancellationToken.None, model: "gemini-4-hydrogen", failover: []);
        Assert.False(string.IsNullOrWhiteSpace(gated.Error));
        Assert.Contains("free quota", gated.Error);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task OpenRouterClient_skips_cooled_down_model_and_succeeds_on_next_free_model()
    {
        var tracker = Tracker();
        tracker.RecordAttempt("openrouter", First, 0, rateLimited: true, dailyExhausted: false, cooldownSeconds: 60);
        var sent = new List<string>();
        var client = OpenRouterClient(_ => Answer("second answer"), tracker, sent);

        var response = await client.ChatAsync("hi", null, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal([Second], sent);
        Assert.Null(response.Error);
        Assert.Equal("second answer", response.Content);
        Assert.False(tracker.CanAccept("openrouter", First).Allowed);
        Assert.True(tracker.CanAccept("openrouter", Second).Allowed);
    }
}
