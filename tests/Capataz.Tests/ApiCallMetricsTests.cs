using System.Net;
using Capataz.Core;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class ApiCallMetricsTests
{
    [Fact]
    public void Add_sums_each_counter_and_accepts_missing_metrics()
    {
        var calls = new ApiCallMetrics(5, 2, 1, 3);
        Assert.Equal(calls, calls.Add(null));
        Assert.Equal(calls, ApiCallMetrics.Zero.Add(calls));
        Assert.Equal(new ApiCallMetrics(9, 3, 3, 5), calls.Add(new ApiCallMetrics(4, 1, 2, 2)));
    }

    [Fact]
    public void Accumulate_keeps_known_counts_across_repairs_and_legacy_events()
    {
        var legacy = new WorkerFinished(1, null, 10, false, false, null);
        var first = legacy with { ApiCalls = new ApiCallMetrics(2, 1, 1, 1) };
        var last = legacy with { ExitCode = 0, ApiCalls = new ApiCallMetrics(3, 1, 0, 1) };

        Assert.Null(WorkerFinished.Accumulate(legacy, legacy).ApiCalls);
        Assert.Equal(first.ApiCalls, WorkerFinished.Accumulate(first, legacy).ApiCalls);
        Assert.Equal(last.ApiCalls, WorkerFinished.Accumulate(legacy, last).ApiCalls);
        Assert.Equal(new ApiCallMetrics(5, 2, 1, 2), WorkerFinished.Accumulate(first, last).ApiCalls);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "{}", 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{}", 0)]
    [InlineData(HttpStatusCode.OK, "invalid", 0)]
    [InlineData(HttpStatusCode.OK, "{}", 0)]
    [InlineData(HttpStatusCode.OK, """{"candidates":[{}]}""", 0)]
    public async Task Gemini_counts_failed_calls_before_a_successful_rotation(HttpStatusCode status, string body, int hits)
    {
        var result = await RunAsync(status, body, rotate: true);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new ApiCallMetrics(2, 1, hits, 1), result.ApiCalls);
    }

    [Fact]
    public async Task Gemini_counts_the_last_failure_without_an_extra_retry()
    {
        var result = await RunAsync(HttpStatusCode.TooManyRequests, "{}", rotate: false);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(new ApiCallMetrics(1, 0, 1, 1), result.ApiCalls);
    }

    private static async Task<WorkerResult> RunAsync(HttpStatusCode status, string body, bool rotate)
    {
        var options = new GeminiOptions { Enabled = true, ModelRotation = rotate, RotationModels = ["gemini-3.8-flash"] };
        using var http = new HttpClient(new Replies(status, body));
        var worker = new GeminiWorker(Options.Create(new CapatazOptions { Gemini = options }), http, environment: _ => "key");
        return await worker.RunAsync(Directory.GetCurrentDirectory(), "Hello", TimeSpan.FromSeconds(30),
            _ => ValueTask.CompletedTask, CancellationToken.None);
    }

    private sealed class Replies(HttpStatusCode status, string body) : HttpMessageHandler
    {
        private bool _first = true;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var first = _first;
            _first = false;
            return Task.FromResult(new HttpResponseMessage(first ? status : HttpStatusCode.OK)
            {
                Content = new StringContent(first ? body : """{"candidates":[{"content":{"parts":[{"text":"done"}]}}]}"""),
            });
        }
    }
}
