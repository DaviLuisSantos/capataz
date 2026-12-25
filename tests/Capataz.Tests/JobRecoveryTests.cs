using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capataz.Tests;

/// <summary>Which jobs a start of the server brings back by itself: the event log is the queue.</summary>
public class JobRecoveryTests
{
    private static readonly (string, object) Interrupted = Failed(CapatazInitializer.InterruptedReason);
    private static readonly (string, object) Stopped = Failed(JobRunner.ShutdownReason);
    private static readonly (string, object) Resumed = (JobEventTypes.JobResumed, new JobResumed([]));
    private static readonly (string, object) PauseAsked = (JobEventTypes.JobPauseRequested, new JobPauseRequested("test"));

    private static (string, object) Failed(string reason) => (JobEventTypes.JobFailed, new JobFailed(reason, []));

    [Fact]
    public async Task A_start_brings_back_what_an_earlier_one_left_within_the_limits_and_never_a_paused_job()
    {
        await using var h = await CoreHarness.CreateAsync();
        var clock = new SetClock();
        var store = new SqliteEventStore(h.Db, h.Hub, clock);
        async Task Job(string id, params (string Type, object Payload)[] events)
        {
            var scope = new EventScope(id, null);
            await store.AppendAsync(id, JobEventTypes.JobCreated,
                new JobCreated("no-such-folder", "Build the thing", null, null, ["fake"], "HEAD", "abc", false), scope);
            foreach (var (type, payload) in events)
                await store.AppendAsync(id, type, payload, scope);
        }

        clock.Now = UsageEnv.Utc(2026, 12, 8, 12);
        await Job("too-old", Interrupted);
        clock.Now = UsageEnv.Utc(2026, 12, 10, 11);
        await Job("recovery-cut", Interrupted);
        await Job("resumed-twice", Interrupted, Resumed, Stopped, Resumed, Stopped);
        await Job("gave-up", Interrupted, Resumed, Stopped, Resumed, Stopped, Resumed, Stopped);
        await Job("got-somewhere", Interrupted, Resumed, Stopped, Resumed, Stopped, Resumed);
        await store.AppendAsync("got-somewhere-task", EventTypes.TaskCompleted, new TaskCompleted(true),
            new EventScope("got-somewhere", "A"));
        await store.AppendAsync("got-somewhere", JobEventTypes.JobFailed, new JobFailed(JobRunner.ShutdownReason, ["A"]),
            new EventScope("got-somewhere", null));
        await Job("failed-by-itself", Failed("build failed"));
        await Job("cancelled", (JobEventTypes.JobCancelled, new JobCancelled(JobRunner.CancelledReason, [])));
        await Job("paused-then-stopped", PauseAsked, Stopped);
        await Job("paused-then-crashed", PauseAsked);
        await Job("crashed");

        clock.Now = UsageEnv.Utc(2026, 12, 10, 12);
        var initializer = new CapatazInitializer(
            h.Db, store, h.Queue, h.Worktrees, h.Paths, clock, NullLogger<CapatazInitializer>.Instance);
        await initializer.InitializeAsync();

        Assert.Equal(["crashed", "got-somewhere", "recovery-cut", "resumed-twice"],
            initializer.AutoResumeJobIds.Order(StringComparer.Ordinal));
        var paused = JobProjection.Fold(await store.ReadJobAsync("paused-then-crashed"), clock.Now);
        Assert.Equal(JobStatus.Cancelled, paused.Status);
        Assert.True(paused.Paused);
    }

    private sealed class SetClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
