using Capataz.Core;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class WorkerHealthTests
{
    private sealed class FakeTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void OpensCircuitAfterThresholdAndReopensHalfOpenAfterCooldown()
    {
        var clock = new FakeTime(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));
        var options = Options.Create(new CapatazOptions
        {
            CircuitBreaker = new CircuitBreakerOptions { Enabled = true, FailureThreshold = 3, CooldownSeconds = 120 },
        });
        var tracker = new WorkerHealthTracker(options, clock);

        Assert.True(tracker.IsAvailable("dsh"));
        tracker.RecordFailure("dsh", "worker timed out");
        tracker.RecordFailure("dsh", "worker timed out");
        Assert.True(tracker.IsAvailable("dsh"));

        tracker.RecordFailure("dsh", "worker_denied: git");
        Assert.False(tracker.IsAvailable("dsh"));
        var status = tracker.GetStatus("dsh");
        Assert.False(status.Healthy);
        Assert.Equal(3, status.ConsecutiveFailures);
        Assert.Equal(clock.Now.AddSeconds(120), status.CircuitOpenUntil);

        clock.Now = clock.Now.AddSeconds(119);
        Assert.False(tracker.IsAvailable("dsh"));

        clock.Now = clock.Now.AddSeconds(1);
        Assert.True(tracker.IsAvailable("dsh"));
        Assert.True(tracker.GetStatus("dsh").Healthy);

        tracker.RecordSuccess("dsh");
        var reset = tracker.GetStatus("dsh");
        Assert.Equal(0, reset.ConsecutiveFailures);
        Assert.Null(reset.CircuitOpenUntil);
        Assert.Null(reset.LastFailureReason);
    }

    [Fact]
    public void DistinguishesHealthFailuresFromNormalBuildOrCodeFailures()
    {
        Assert.True(WorkerHealthTracker.IsHealthFailure("anything", timedOut: true));
        Assert.True(WorkerHealthTracker.IsHealthFailure("worker_denied: command failed", timedOut: false));
        Assert.True(WorkerHealthTracker.IsHealthFailure("stuck_loop: repeated read", timedOut: false));
        Assert.True(WorkerHealthTracker.IsHealthFailure("worker error: 429 rate limit", timedOut: false));
        Assert.False(WorkerHealthTracker.IsHealthFailure("build failed: CS1002", timedOut: false));
        Assert.False(WorkerHealthTracker.IsHealthFailure("verification failed (exit 1)", timedOut: false));
        Assert.False(WorkerHealthTracker.IsHealthFailure(null, timedOut: false));
    }

    [Theory]
    [InlineData("QUOTA (402): Insufficient Balance")]
    [InlineData("dsh: AUTH_FAILED: invalid api key")]
    [InlineData("HTTP 401 Unauthorized")]
    public void OpensCircuitImmediatelyOnFatalQuotaOrAuthFailure(string reason)
    {
        var clock = new FakeTime(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));
        var tracker = new WorkerHealthTracker(Options.Create(new CapatazOptions
        {
            CircuitBreaker = new CircuitBreakerOptions { Enabled = true, FailureThreshold = 3, CooldownSeconds = 120, FatalCooldownSeconds = 1800 },
        }), clock);

        tracker.RecordFailure("dsh", reason);

        Assert.False(tracker.IsAvailable("dsh"));
        var status = tracker.GetStatus("dsh");
        Assert.Equal(1, status.ConsecutiveFailures);
        Assert.Equal(clock.Now.AddSeconds(1800), status.CircuitOpenUntil);
    }
}
