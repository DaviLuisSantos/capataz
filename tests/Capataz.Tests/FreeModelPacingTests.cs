using System.Net;
using System.Text;
using Capataz.Core;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>Parallel work on free models stays inside each per-minute limit: it spreads over the models and waits its turn.</summary>
public class FreeModelPacingTests
{
    private static readonly IOptions<CapatazOptions> TwoPerMinute = Options.Create(new CapatazOptions
    {
        OpenRouter = new OpenRouterOptions { Enabled = true, MaxRequestsPerMinute = 2 },
        Gemini = new GeminiOptions
        {
            Enabled = true, FreeTierOnly = true, FreeModels = ["gemini-a", "gemini-b"], Model = "gemini-a",
            FreeLimits = { ["gemini-a"] = new() { RequestsPerMinute = 1 }, ["gemini-b"] = new() { RequestsPerMinute = 1 } },
        },
    });

    [Fact]
    public void A_slot_is_taken_when_the_request_starts_and_each_gemini_model_has_its_own()
    {
        var clock = new ManualTimers();
        var quota = Build.FreeQuotaTracker(TwoPerMinute, null, clock);

        Assert.True(quota.TryStart("gemini", "gemini-a").Allowed);
        clock.Advance(TimeSpan.FromSeconds(20));
        var full = quota.TryStart("gemini", "gemini-a");
        Assert.True(full is { Allowed: false, Paced: true });
        Assert.Equal(TimeSpan.FromSeconds(40), full.RetryAt - clock.GetUtcNow());
        Assert.True(quota.TryStart("gemini", "gemini-b").Allowed);

        // The answer does not take a second slot.
        quota.RecordAttempt("gemini", "gemini-a", 10, rateLimited: false, dailyExhausted: false);
        Assert.Equal(1, quota.GetSnapshot("gemini", "gemini-a").RequestsLastMinute);
        clock.Advance(TimeSpan.FromSeconds(40));
        Assert.True(quota.TryStart("gemini", "gemini-a").Allowed);
    }

    [Fact]
    public async Task The_gateway_holds_the_request_over_the_limit_and_sends_it_when_the_minute_passes()
    {
        var clock = new ManualTimers();
        var sent = 0;
        using var upstream = new HttpClient(new Answers((request, _) =>
        {
            Interlocked.Increment(ref sent);
            Assert.Equal("https://upstream.test/api/v1/chat/completions", request.RequestUri!.ToString());
            Assert.Equal("Bearer key", request.Headers.Authorization!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: ok\n\n", Encoding.UTF8, "text/event-stream"),
            });
        }));
        var quota = Build.FreeQuotaTracker(TwoPerMinute, null, clock);
        using var gateway = new OpenRouterGateway(quota, clock, "https://upstream.test/api/v1", upstream);
        var held = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lane = gateway.Open(wait =>
        {
            if (wait is { } time)
                held.TrySetResult(time);
            return ValueTask.CompletedTask;
        })!;
        using var client = new HttpClient();

        async Task<(HttpStatusCode, string)> CallAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, lane.BaseUrl + "/chat/completions")
            {
                Content = new StringContent("""{"model":"a/b:free"}""", Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("Authorization", "Bearer key");
            using var response = await client.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        Assert.Equal((HttpStatusCode.OK, "data: ok\n\n"), await CallAsync());
        Assert.Equal(HttpStatusCode.OK, (await CallAsync()).Item1);
        var third = CallAsync();
        var wait = await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, sent);
        Assert.True(lane.Waiting);

        // The timer is set right after the notice: keep moving the clock until the request goes.
        for (var i = 0; !third.IsCompleted && i < 200; i++)
        {
            clock.Advance(wait);
            await Task.WhenAny(third, Task.Delay(20));
        }
        Assert.Equal(HttpStatusCode.OK, (await third.WaitAsync(TimeSpan.FromSeconds(10))).Item1);
        Assert.Equal(3, sent);
    }

    [Fact]
    public async Task Gemini_waits_for_the_minute_when_every_model_is_at_its_limit()
    {
        var clock = new ManualTimers();
        var tried = new List<string>();
        var handler = new Answers((request, _) =>
        {
            lock (tried) tried.Add(request.RequestUri!.AbsolutePath.Split('/')[^1].Split(':')[0]);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"candidates":[{"content":{"parts":[{"text":"done"}]}}]}""", Encoding.UTF8, "application/json"),
            });
        });
        var quota = Build.FreeQuotaTracker(TwoPerMinute, null, clock);
        var worker = new GeminiWorker(TwoPerMinute, new HttpClient(handler), clock, _ => "key", quota);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<WorkerResult> Run() => worker.RunAsync(".", "hi", TimeSpan.FromMinutes(5), line =>
        {
            if (line.Text.Contains("waiting"))
                waiting.TrySetResult();
            return ValueTask.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal(0, (await Run()).ExitCode);
        Assert.Equal(0, (await Run()).ExitCode);
        var third = Run();
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["gemini-a", "gemini-b"], tried);

        for (var i = 0; !third.IsCompleted && i < 200; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.WhenAny(third, Task.Delay(5));
        }
        Assert.Equal(0, (await third.WaitAsync(TimeSpan.FromSeconds(10))).ExitCode);
        Assert.Equal(3, tried.Count);
    }

    [Fact]
    public async Task A_gemini_model_that_hangs_is_skipped_by_the_next_run()
    {
        var tried = new List<string>();
        var options = Options.Create(new CapatazOptions
        {
            Gemini = new GeminiOptions
            {
                Enabled = true, FreeTierOnly = true, FreeModels = ["gemini-a", "gemini-b"], Model = "gemini-a", TimeoutSeconds = 1,
            },
        });
        var handler = new Answers(async (request, ct) =>
        {
            var model = request.RequestUri!.AbsolutePath.Split('/')[^1].Split(':')[0];
            tried.Add(model);
            if (model == "gemini-a")
                await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"candidates":[{"content":{"parts":[{"text":"done"}]}}]}""", Encoding.UTF8, "application/json"),
            };
        });
        var worker = new GeminiWorker(options, new HttpClient(handler), environment: _ => "key", freeQuota: Build.FreeQuotaTracker(options));
        Task<WorkerResult> Run() => worker.RunAsync(".", "hi", TimeSpan.FromMinutes(1), _ => ValueTask.CompletedTask, CancellationToken.None);

        Assert.Equal(0, (await Run()).ExitCode);
        Assert.Equal(0, (await Run()).ExitCode);
        Assert.Equal(["gemini-a", "gemini-b", "gemini-b"], tried);
    }

    private sealed class Answers(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            answer(request, cancellationToken);
    }
}
