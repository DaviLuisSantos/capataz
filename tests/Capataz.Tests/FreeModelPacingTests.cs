using System.Net;
using System.Text;
using Capataz.Core;
using Capataz.Core.Jobs;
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

        Assert.Equal((HttpStatusCode.OK, "data: ok\n\n"), await CallAsync(client, lane));
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(client, lane)).Status);
        var third = CallAsync(client, lane);
        var wait = await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, sent);
        Assert.True(lane.Waiting);

        // The timer is set right after the notice: keep moving the clock until the request goes.
        for (var i = 0; !third.IsCompleted && i < 200; i++)
        {
            clock.Advance(wait);
            await Task.WhenAny(third, Task.Delay(20));
        }
        Assert.Equal(HttpStatusCode.OK, (await third.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        Assert.Equal(3, sent);
    }

    [Fact]
    public async Task The_gateway_holds_a_request_and_its_retries_for_a_minute_at_most()
    {
        var clock = new ManualTimers();
        var quota = Build.FreeQuotaTracker(TwoPerMinute, null, clock);
        void FillTheMinute()
        {
            quota.TryStart("openrouter", "a/b:free");
            quota.TryStart("openrouter", "a/b:free");
        }
        using var gateway = new OpenRouterGateway(quota, clock, "https://upstream.test/api/v1");
        var waits = new List<TimeSpan>();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lane = gateway.Open(wait =>
        {
            if (wait is { } time)
            {
                waits.Add(time);
                held.TrySetResult();
            }
            else
            {
                // Other runs take the slots first.
                FillTheMinute();
                released.TrySetResult();
            }
            return ValueTask.CompletedTask;
        })!;
        using var client = new HttpClient();

        FillTheMinute();
        var call = CallAsync(client, lane);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The timer is set right after the notice: move the clock until it fires.
        for (var i = 0; !released.Task.IsCompleted && i < 20; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(60));
            await Task.WhenAny(released.Task, Task.Delay(500));
        }

        var (status, body) = await call.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.TooManyRequests, status);
        Assert.Contains("per-minute", body);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await CallAsync(client, lane).WaitAsync(TimeSpan.FromSeconds(10))).Status);
        Assert.Equal([TimeSpan.FromSeconds(60)], waits);
        Assert.True(lane.Refused);
    }

    [Fact]
    public async Task The_gateway_refuses_at_once_a_request_whose_slot_comes_after_the_end_of_the_run()
    {
        var clock = new ManualTimers();
        var quota = Build.FreeQuotaTracker(TwoPerMinute, null, clock);
        quota.TryStart("openrouter", "a/b:free");
        quota.TryStart("openrouter", "a/b:free");
        using var gateway = new OpenRouterGateway(quota, clock, "https://upstream.test/api/v1");
        var waited = false;
        using var lane = gateway.Open(_ =>
        {
            waited = true;
            return ValueTask.CompletedTask;
        }, TimeSpan.FromSeconds(30))!;
        using var client = new HttpClient();

        var (status, _) = await CallAsync(client, lane).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(HttpStatusCode.TooManyRequests, status);
        Assert.False(waited);
    }

    private static async Task<(HttpStatusCode Status, string Body)> CallAsync(HttpClient client, OpenRouterGateway.Lane lane)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, lane.BaseUrl + "/chat/completions")
        {
            Content = new StringContent("""{"model":"a/b:free"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Authorization", "Bearer key");
        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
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

    [Fact]
    public async Task A_gemini_model_that_is_down_is_not_reported_as_the_quota_of_the_others()
    {
        var options = Options.Create(new CapatazOptions
        {
            Gemini = new GeminiOptions
            {
                Enabled = true, FreeTierOnly = true, FreeModels = ["gemini-a", "gemini-b"], Model = "gemini-a",
                FreeLimits = { ["gemini-a"] = new() { RequestsPerDay = 0 } },
            },
        });
        using var http = new HttpClient(new Answers((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("overloaded") })));
        var worker = new GeminiWorker(options, http, environment: _ => "key", freeQuota: Build.FreeQuotaTracker(options));

        var result = await worker.RunAsync(".", "hi", TimeSpan.FromMinutes(1), _ => ValueTask.CompletedTask, CancellationToken.None);

        // A quota failure would keep every Gemini model out for hours.
        Assert.Equal(FailureClass.TransientInfra, FailureClassifier.Classify(result.FailureReason).Class);
    }

    [Fact]
    public async Task A_plan_does_not_wait_for_a_slow_model_alone()
    {
        var clock = new ManualTimers();
        var options = Options.Create(new CapatazOptions
        {
            OpenRouter = new OpenRouterOptions { Enabled = true, Models = ["a/slow:free", "a/quick:free", "a/other:free"], FirstTokenTimeoutSeconds = 0 },
        });
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowStopped = false;
        var asked = new List<string>();
        using var http = new HttpClient(new Answers(async (request, ct) =>
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            lock (asked) asked.Add(body.Contains("a/slow") ? "slow" : body.Contains("a/quick") ? "quick" : "other");
            if (body.Contains("a/slow"))
            {
                slowStarted.SetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { slowStopped = true; }
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"plan"}}]}""", Encoding.UTF8, "application/json"),
            };
        }));
        var quota = Build.FreeQuotaTracker(options, null, clock);
        var client = new OpenRouterClient(options, clock, quota, http, _ => "key");

        var plan = client.ChatAsync("hi", null, TimeSpan.FromMinutes(5), CancellationToken.None);
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["slow"], asked);
        for (var i = 0; !plan.IsCompleted && i < 200; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.WhenAny(plan, Task.Delay(5));
        }

        var answer = await plan.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(("plan", "a/quick:free"), (answer.Content, answer.Model));
        Assert.Equal(["slow", "quick"], asked);
        Assert.True(slowStopped);
        // The one given up on was sent: it counts.
        Assert.Equal(2, quota.GetSnapshot("openrouter").UsedRequestsToday);
    }

    [Theory]
    // The first one took 50 s: the others get as long again, not the whole limit.
    [InlineData(50, 1, 240, 100)]
    [InlineData(8, 1, 240, 38)]
    // Two of three make the majority: half of the time, and never later than before.
    [InlineData(80, 2, 100, 100)]
    [InlineData(60, 2, 240, 90)]
    [InlineData(200, 1, 240, 240)]
    public void Explorers_do_not_wait_for_the_slowest(int elapsed, int useful, int until, int expected) =>
        Assert.Equal(expected, ExplorerPace.StopAt(
            TimeSpan.FromSeconds(elapsed), useful, 3, TimeSpan.FromSeconds(until)).TotalSeconds);

    private sealed class Answers(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            answer(request, cancellationToken);
    }
}
