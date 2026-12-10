using System.Collections.Concurrent;
using System.Diagnostics;
using Capataz.Core.Events;
using Capataz.Core.Telemetry;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Trace;

namespace Capataz.Tests;

/// <summary>The "Capataz" spans (job, task, repair) and the optional OTLP exporter registration.</summary>
public sealed class TelemetrySpanTests : IDisposable
{
    private const string PassingTest = "git cat-file -e HEAD:FAKE_WORKER.txt";

    private readonly ConcurrentQueue<Activity> _stopped = new();
    private readonly ActivityListener _listener;

    public TelemetrySpanTests()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == CapatazTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _stopped.Enqueue,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public void Dispose() => _listener.Dispose();

    private static JobCreated NewJob() =>
        new("/repo", "do it", null, null, [], "main", "abc", PlanOnly: false);

    [Fact]
    public void Job_span_carries_the_outcome_of_the_terminal_event()
    {
        using (CapatazTelemetry.StartJob("job-ok", NewJob()))
            CapatazTelemetry.Record(JobEventTypes.JobCompleted, new JobCompleted(false, ["a", "b"], []));
        using (CapatazTelemetry.StartJob("job-bad", NewJob()))
            CapatazTelemetry.Record(JobEventTypes.JobFailed, new JobFailed("tests failed", ["a"], "test_failure"));

        var ok = Span(CapatazTelemetry.JobSpan, "capataz.job.id", "job-ok");
        Assert.Equal("completed", ok.GetTagItem("capataz.outcome"));
        Assert.Equal(2, ok.GetTagItem("capataz.job.subtasks_completed"));
        Assert.Equal(ActivityStatusCode.Ok, ok.Status);

        var bad = Span(CapatazTelemetry.JobSpan, "capataz.job.id", "job-bad");
        Assert.Equal("failed", bad.GetTagItem("capataz.outcome"));
        Assert.Equal("test_failure", bad.GetTagItem("capataz.failure_kind"));
        Assert.Equal(ActivityStatusCode.Error, bad.Status);
    }

    [Fact]
    public void Repair_span_carries_worker_tokens_cost_and_result()
    {
        using (CapatazTelemetry.StartRepair("job-r", "s1", "s1", rung: 1, attempt: 2, "claude"))
            CapatazTelemetry.Record(JobEventTypes.RepairFinished,
                new RepairFinished("s1", 1, 2, true, "claude", new TokenUsage(100, 20, 0, 50, 0), 0.25m, 1234, null));

        var span = Span(CapatazTelemetry.RepairSpan, "capataz.job.id", "job-r");
        Assert.Equal("claude", span.GetTagItem("capataz.worker"));
        Assert.Equal(1, span.GetTagItem("capataz.repair.rung"));
        Assert.Equal(2, span.GetTagItem("capataz.repair.attempt"));
        Assert.Equal(100L, span.GetTagItem("capataz.tokens.input"));
        Assert.Equal(50L, span.GetTagItem("capataz.tokens.output"));
        Assert.Equal(0.25, span.GetTagItem("capataz.cost_usd"));
        Assert.Equal("succeeded", span.GetTagItem("capataz.outcome"));
    }

    [Fact]
    public async Task A_task_run_produces_a_span_with_worker_tokens_and_outcome()
    {
        using var factory = new CapatazFactory();
        using var client = factory.CreateClient();
        using var repo = await TempGitRepo.CreateAsync();
        var created = await client.CreateTaskAsync(repo.Path, "fake-delayed", PassingTest, prompt: "Write the fake file");
        await client.ReadEventsAsync(created.Id);

        var span = Span(CapatazTelemetry.TaskSpan, "capataz.task.id", created.Id);
        Assert.Equal("fake-delayed", span.GetTagItem("capataz.worker"));
        Assert.Equal(10L, span.GetTagItem("capataz.tokens.input"));
        Assert.Equal(5L, span.GetTagItem("capataz.tokens.output"));
        Assert.Equal("completed", span.GetTagItem("capataz.outcome"));
        Assert.Equal(0, span.GetTagItem("capataz.exit_code"));
    }

    [Fact]
    public void Without_an_endpoint_no_exporter_is_registered()
    {
        using var factory = new CapatazFactory();
        using var client = factory.CreateClient();
        Assert.Null(factory.Services.GetService<TracerProvider>());
    }

    [Fact]
    public void With_an_endpoint_the_tracer_provider_is_registered()
    {
        using var factory = new CapatazFactory();
        using var host = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Capataz:Telemetry:Otlp:Endpoint", "http://localhost:4317");
            b.UseSetting("Capataz:Telemetry:Otlp:ServiceName", "capataz-test");
        });
        using var client = host.CreateClient();
        Assert.NotNull(host.Services.GetService<TracerProvider>());
    }

    private Activity Span(string name, string tag, string value)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            var found = _stopped.FirstOrDefault(a => a.OperationName == name && (string?)a.GetTagItem(tag) == value);
            if (found is not null || DateTime.UtcNow > deadline)
                return found ?? throw new Xunit.Sdk.XunitException($"No '{name}' span with {tag}={value}.");
            Thread.Sleep(50);
        }
    }
}
