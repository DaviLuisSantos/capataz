using Capataz.Tests.Support;
using System.Net;
using System.Text;
using Capataz.Core;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>FF-T02: <c>FreeTierOnly</c> guardrail and 429 classification in <see cref="GeminiClient"/>.</summary>
public class GeminiFreeGuardrailTests
{
    private sealed class CountingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond(request));
        }
    }

    private static GeminiClient Client(CountingHandler handler, string? apiKey = "test-key")
    {
        var options = new CapatazOptions
        {
            Gemini = new GeminiOptions
            {
                Enabled = true,
                FreeTierOnly = true,
                Model = "gemini-4-hydrogen",
            },
        };
        return Build.GeminiClient(Options.Create(options), new HttpClient(handler), environment: _ => apiKey);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private const string OkBody =
        """{"candidates":[{"content":{"parts":[{"text":"hello"}]}}],"usageMetadata":{"promptTokenCount":10,"candidatesTokenCount":2}}""";

    [Fact]
    public async Task GenerateAsync_blocks_paid_model_without_http_call_when_FreeTierOnly_is_true()
    {
        var handler = new CountingHandler(_ => Json(HttpStatusCode.OK, OkBody));
        var client = Client(handler);

        foreach (var paid in new[] { "gemini-4-carbon", "gemini-4-neon" })
        {
            var response = await client.GenerateAsync("hi", null, TimeSpan.FromSeconds(5), CancellationToken.None, model: paid);
            Assert.False(string.IsNullOrWhiteSpace(response.Error));
            Assert.Contains("FreeTierOnly", response.Error);
        }

        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task GenerateAsync_allows_hydrogen_and_flash_lite_when_FreeTierOnly_is_true()
    {
        var handler = new CountingHandler(_ => Json(HttpStatusCode.OK, OkBody));
        var client = Client(handler);

        var hydrogen = await client.GenerateAsync("hi", null, TimeSpan.FromSeconds(5), CancellationToken.None, model: "gemini-4-hydrogen");
        Assert.Null(hydrogen.Error);
        Assert.Equal("hello", hydrogen.Content);

        var flashLite = await client.GenerateAsync("hi", null, TimeSpan.FromSeconds(5), CancellationToken.None, model: "gemini-3.5-flash-lite");
        Assert.Null(flashLite.Error);
        Assert.Equal("hello", flashLite.Content);

        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task GenerateAsync_classifies_429_per_minute_vs_daily_quota()
    {
        var rpmBody = """{"error":{"code":429,"message":"Resource exhausted. Please try again in 30s. RequestsPerMinutePerProjectPerModel-FreeTier","status":"RESOURCE_EXHAUSTED"}}""";
        var rpmHandler = new CountingHandler(_ => Json(HttpStatusCode.TooManyRequests, rpmBody));
        var rpm = await Client(rpmHandler).GenerateAsync("hi", null, TimeSpan.FromSeconds(5), CancellationToken.None, model: "gemini-4-hydrogen");
        Assert.True(rpm.RateLimited);
        Assert.False(rpm.DailyQuotaExhausted);

        var dailyBody = """{"error":{"code":429,"message":"Quota exceeded for metric GenerateRequestsPerDayPerProjectPerModel limit: 250","status":"RESOURCE_EXHAUSTED"}}""";
        var dailyHandler = new CountingHandler(_ => Json(HttpStatusCode.TooManyRequests, dailyBody));
        var daily = await Client(dailyHandler).GenerateAsync("hi", null, TimeSpan.FromSeconds(5), CancellationToken.None, model: "gemini-4-hydrogen");
        Assert.True(daily.RateLimited);
        Assert.True(daily.DailyQuotaExhausted);
    }

    [Fact]
    public async Task GenerateAsync_falls_back_to_free_model_when_default_model_is_paid_and_FreeTierOnly_is_true()
    {
        Uri? requestedUri = null;
        var handler = new CountingHandler(req =>
        {
            requestedUri = req.RequestUri;
            return Json(HttpStatusCode.OK, OkBody);
        });
        var options = new CapatazOptions
        {
            Gemini = new GeminiOptions
            {
                Enabled = true,
                FreeTierOnly = true,
                Model = "gemini-4-carbon",
            },
        };
        var client = Build.GeminiClient(Options.Create(options), new HttpClient(handler), environment: _ => "test-key");

        Assert.Equal("gemini-4-hydrogen", client.DefaultModel);

        var response = await client.GenerateAsync("hi", null, TimeSpan.FromSeconds(5), CancellationToken.None, model: null);
        Assert.Null(response.Error);
        Assert.Equal("hello", response.Content);
        Assert.Equal(1, handler.Calls);
        Assert.NotNull(requestedUri);
        Assert.Contains("gemini-4-hydrogen", requestedUri!.ToString());
    }

    [Fact]
    public async Task GenerateAsync_fails_over_to_next_free_model_on_429()
    {
        var tried = new List<string>();
        var handler = new CountingHandler(req =>
        {
            var uri = req.RequestUri!.ToString();
            tried.Add(uri);
            if (uri.Contains("gemini-4-hydrogen"))
                return Json(HttpStatusCode.TooManyRequests, """{"error":{"code":429,"message":"You exceeded your current quota, please check your plan and billing details."}}""");
            return Json(HttpStatusCode.OK, OkBody);
        });

        var response = await Client(handler).GenerateAsync("hi", null, TimeSpan.FromSeconds(5), CancellationToken.None, model: "gemini-4-hydrogen");

        Assert.Null(response.Error);
        Assert.Equal("hello", response.Content);
        Assert.Equal(2, tried.Count);
        Assert.Contains("gemini-4-hydrogen", tried[0]);
        Assert.Contains("gemini-3.8-flash", tried[1]);
    }

    [Fact]
    public async Task GeminiWorker_blocks_paid_model_and_fails_over_on_429_when_FreeTierOnly_is_true()
    {
        var tried = new List<string>();
        var handler = new CountingHandler(req =>
        {
            var uri = req.RequestUri!.ToString();
            tried.Add(uri);
            if (uri.Contains("gemini-4-hydrogen"))
                return Json(HttpStatusCode.TooManyRequests, """{"error":{"code":429,"message":"You exceeded your current quota, please check your plan and billing details."}}""");
            return Json(HttpStatusCode.OK, OkBody);
        });
        var options = new CapatazOptions
        {
            Gemini = new GeminiOptions
            {
                Enabled = true,
                FreeTierOnly = true,
                Model = "gemini-4-hydrogen",
            },
        };
        var worker = new GeminiWorker(Options.Create(options), new HttpClient(handler), environment: _ => "test-key");

        var blocked = await worker.RunAsync(".", "hi", TimeSpan.FromSeconds(5), _ => ValueTask.CompletedTask, CancellationToken.None,
            new WorkerSettings(Model: "gemini-4-carbon"));
        Assert.NotEqual(0, blocked.ExitCode);
        Assert.Contains("FreeTierOnly", blocked.FailureReason);
        Assert.Empty(tried);

        var ok = await worker.RunAsync(".", "hi", TimeSpan.FromSeconds(5), _ => ValueTask.CompletedTask, CancellationToken.None);
        Assert.Equal(0, ok.ExitCode);
        Assert.Equal("hello", ok.FinalMessage);
        Assert.Equal(2, tried.Count);
        Assert.Contains("gemini-4-hydrogen", tried[0]);
        Assert.Contains("gemini-3.8-flash", tried[1]);
    }

    /// <summary>Hydrogen answers with the given status, or never when it is 0; the other models work.</summary>
    private sealed class BrokenHydrogen(int status) : HttpMessageHandler
    {
        public List<string> Tried { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.ToString();
            Tried.Add(uri);
            if (!uri.Contains("gemini-4-hydrogen"))
                return Json(HttpStatusCode.OK, OkBody);
            if (status == 0)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return Json((HttpStatusCode)status, """{"error":{"message":"The model is down."}}""");
        }
    }

    private static IOptions<CapatazOptions> FreeOptions(int timeoutSeconds) => Options.Create(new CapatazOptions
    {
        Gemini = new GeminiOptions
        {
            Enabled = true, FreeTierOnly = true, Model = "gemini-4-hydrogen", TimeoutSeconds = timeoutSeconds,
        },
    });

    [Theory]
    [InlineData(503)]
    [InlineData(404)]
    [InlineData(0)]
    [Trait("Category", "Slow")]
    public async Task GenerateAsync_fails_over_when_the_model_is_down_missing_or_silent(int status)
    {
        var handler = new BrokenHydrogen(status);
        var client = Build.GeminiClient(FreeOptions(1), new HttpClient(handler), environment: _ => "test-key");

        var response = await client.GenerateAsync("hi", null, TimeSpan.FromSeconds(4), CancellationToken.None);

        Assert.Null(response.Error);
        Assert.Equal("hello", response.Content);
        Assert.Equal(2, handler.Tried.Count);
    }

    [Fact]
    public async Task GeminiClient_does_not_retry_same_model_on_503_and_fails_over_immediately()
    {
        var handler = new BrokenHydrogen(503);
        var clock = new ManualTimers();
        var quota = Build.FreeQuotaTracker(FreeOptions(1), null, clock);
        var client = Build.GeminiClient(FreeOptions(1), new HttpClient(handler), clock, _ => "test-key", quota);

        var first = await client.GenerateAsync("hi", null, TimeSpan.FromSeconds(4), CancellationToken.None);
        var second = await client.GenerateAsync("hi", null, TimeSpan.FromSeconds(4), CancellationToken.None);

        // Once by the first call; the second one finds it cooling down and does not spend its allowance.
        Assert.Equal("hello", first.Content);
        Assert.Equal("hello", second.Content);
        Assert.Single(handler.Tried, u => u.Contains("gemini-4-hydrogen"));
        var snapshot = quota.GetSnapshot("gemini", "gemini-4-hydrogen");
        Assert.False(snapshot.DailyExhausted);
        Assert.Equal(clock.GetUtcNow().AddSeconds(300), snapshot.CooldownUntil);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GenerateAsync_fails_over_only_to_the_models_given(bool light)
    {
        var handler = new BrokenHydrogen(503);
        var client = Build.GeminiClient(FreeOptions(1), new HttpClient(handler), environment: _ => "test-key");

        var response = await client.GenerateAsync("hi", null, TimeSpan.FromSeconds(4), CancellationToken.None,
            failover: light ? ["gemini-3.5-flash-lite"] : []);

        Assert.Equal(light ? "gemini-3.5-flash-lite" : "gemini-4-hydrogen", response.Model);
        Assert.Equal(light, response.Error is null);
        Assert.Equal(light ? 2 : 1, handler.Tried.Count);
    }

    [Fact]
    public async Task GenerateAsync_never_fails_over_to_the_main_model()
    {
        var tried = new List<string>();
        var handler = new CountingHandler(req =>
        {
            tried.Add(req.RequestUri!.ToString());
            return Json(HttpStatusCode.ServiceUnavailable, """{"error":{"message":"The model is down."}}""");
        });
        var client = Build.GeminiClient(FreeOptions(1), new HttpClient(handler), environment: _ => "test-key");

        var response = await client.GenerateAsync("hi", null, TimeSpan.FromSeconds(4), CancellationToken.None, model: "gemini-3.6-flash");

        Assert.NotNull(response.Error);
        Assert.True(tried.Count > 1);
        Assert.DoesNotContain(tried, u => u.Contains("gemini-4-hydrogen"));
    }

    [Fact]
    public async Task GenerateAsync_does_not_try_other_models_with_a_bad_key()
    {
        var handler = new BrokenHydrogen(401);
        var client = Build.GeminiClient(FreeOptions(1), new HttpClient(handler), environment: _ => "test-key");

        var response = await client.GenerateAsync("hi", null, TimeSpan.FromSeconds(4), CancellationToken.None);

        Assert.NotNull(response.Error);
        Assert.Single(handler.Tried);
    }

    [Theory]
    [InlineData(503)]
    [InlineData(404)]
    [InlineData(0)]
    [Trait("Category", "Slow")]
    public async Task GeminiWorker_fails_over_when_the_model_is_down_missing_or_silent(int status)
    {
        var handler = new BrokenHydrogen(status);
        var worker = new GeminiWorker(FreeOptions(1), new HttpClient(handler), environment: _ => "test-key");

        var result = await worker.RunAsync(".", "hi", TimeSpan.FromSeconds(20), _ => ValueTask.CompletedTask, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("hello", result.FinalMessage);
        Assert.Equal(2, handler.Tried.Count);
    }
}
