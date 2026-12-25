using System.Net;
using System.Text;
using Capataz.Core;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>How long the gateway holds a request for a slot of the per-minute limit.</summary>
public class OpenRouterGatewayTests
{
    private static readonly IOptions<CapatazOptions> TwoPerMinute = Options.Create(new CapatazOptions
    {
        OpenRouter = new OpenRouterOptions { Enabled = true, MaxRequestsPerMinute = 2 },
    });

    private sealed class Upstream : HttpMessageHandler
    {
        public int Sent;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Sent);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: ok\n\n", Encoding.UTF8, "text/event-stream"),
            });
        }
    }

    private static async Task<HttpStatusCode> CallAsync(OpenRouterGateway.Lane lane)
    {
        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, lane.BaseUrl + "/chat/completions")
        {
            Content = new StringContent("""{"model":"a/b:free"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Authorization", "Bearer key");
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public void A_request_is_held_for_at_most_sixty_seconds() =>
        Assert.True(OpenRouterGateway.MaxHold <= TimeSpan.FromSeconds(60));

    [Fact]
    public async Task A_request_with_a_slot_available_is_forwarded()
    {
        var clock = new ManualTimers();
        var upstream = new Upstream();
        using var http = new HttpClient(upstream);
        using var gateway = new OpenRouterGateway(Build.FreeQuotaTracker(TwoPerMinute, null, clock), clock, "https://upstream.test/api/v1", http);
        using var lane = gateway.Open(_ => ValueTask.CompletedTask, TimeSpan.FromSeconds(5))!;

        Assert.Equal(HttpStatusCode.OK, await CallAsync(lane));
        Assert.Equal(1, upstream.Sent);
    }

    [Fact]
    public async Task A_request_that_does_not_fit_in_the_time_the_run_has_left_is_refused_instead_of_held()
    {
        var clock = new ManualTimers();
        var upstream = new Upstream();
        using var http = new HttpClient(upstream);
        using var gateway = new OpenRouterGateway(Build.FreeQuotaTracker(TwoPerMinute, null, clock), clock, "https://upstream.test/api/v1", http);
        using var open = gateway.Open(_ => ValueTask.CompletedTask)!;
        Assert.Equal(HttpStatusCode.OK, await CallAsync(open));
        Assert.Equal(HttpStatusCode.OK, await CallAsync(open));

        // The minute is full and a slot is some 60 s away; this run has 10 s.
        using var shortRun = gateway.Open(_ => ValueTask.CompletedTask, TimeSpan.FromSeconds(10))!;
        var status = await CallAsync(shortRun).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(HttpStatusCode.TooManyRequests, status);
        Assert.False(shortRun.Waiting);
        Assert.Equal(2, upstream.Sent);
    }

    [Fact]
    public async Task A_cancelled_wait_does_not_take_a_slot()
    {
        var clock = new ManualTimers();
        var upstream = new Upstream();
        using var http = new HttpClient(upstream);
        using var gateway = new OpenRouterGateway(Build.FreeQuotaTracker(TwoPerMinute, null, clock), clock, "https://upstream.test/api/v1", http);
        using var open = gateway.Open(_ => ValueTask.CompletedTask)!;
        Assert.Equal(HttpStatusCode.OK, await CallAsync(open));
        Assert.Equal(HttpStatusCode.OK, await CallAsync(open));

        using var cancel = new CancellationTokenSource();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var waiting = gateway.Open(wait =>
        {
            if (wait is not null)
                held.TrySetResult();
            return ValueTask.CompletedTask;
        }, TimeSpan.FromMinutes(5), cancel.Token)!;
        var third = CallAsync(waiting);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancel.CancelAsync();
        try { await third.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (HttpRequestException) { } // the gateway hangs up on a run that stopped
        Assert.False(waiting.Waiting);
        Assert.Equal(2, upstream.Sent);

        // The minute passes: both slots are free again, which would not hold if the cancelled request had kept one.
        clock.Advance(TimeSpan.FromSeconds(61));
        using var next = gateway.Open(_ => ValueTask.CompletedTask)!;
        Assert.Equal(HttpStatusCode.OK, await CallAsync(next));
        Assert.Equal(HttpStatusCode.OK, await CallAsync(next));
        Assert.Equal(4, upstream.Sent);
    }
}
