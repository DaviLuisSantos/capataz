using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Budget;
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

    private static FakeTime Clock() => new(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));

    private static IOptions<CapatazOptions> Settings(Action<CapatazOptions>? configure = null)
    {
        var options = new CapatazOptions
        {
            CircuitBreaker = new CircuitBreakerOptions
            {
                Enabled = true, FailureThreshold = 3, CooldownSeconds = 120, FatalCooldownSeconds = 1800,
            },
        };
        configure?.Invoke(options);
        return Options.Create(options);
    }

    private static void Open(WorkerHealthTracker tracker, string worker, string? model = null)
    {
        for (var i = 0; i < 3; i++)
            tracker.RecordFailure(worker, "worker timed out", model);
    }

    private static void AssertCooldown(double seconds, DateTimeOffset now, DateTimeOffset? until)
    {
        Assert.NotNull(until);
        Assert.InRange((until.Value - now).TotalSeconds, seconds * 0.8, seconds * 1.2);
    }

    [Fact]
    public void OpensCircuitAfterThresholdAndClosesAfterHalfOpenSuccess()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(), clock);

        Assert.True(tracker.IsAvailable("dsh"));
        tracker.RecordFailure("dsh", "worker timed out");
        tracker.RecordFailure("dsh", "worker timed out");
        Assert.True(tracker.IsAvailable("dsh"));

        tracker.RecordFailure("dsh", "worker error: connection reset");
        Assert.False(tracker.IsAvailable("dsh"));
        Assert.False(tracker.TryAcquire("dsh"));
        var status = tracker.GetStatus("dsh");
        Assert.False(status.Healthy);
        Assert.Equal(CircuitState.Open, status.State);
        Assert.Equal(3, status.ConsecutiveFailures);
        AssertCooldown(120, clock.Now, status.CircuitOpenUntil);

        clock.Now = status.CircuitOpenUntil!.Value.AddSeconds(-1);
        Assert.False(tracker.IsAvailable("dsh"));

        clock.Now = status.CircuitOpenUntil!.Value;
        Assert.True(tracker.IsAvailable("dsh"));
        Assert.True(tracker.GetStatus("dsh").Healthy);
        Assert.Equal(CircuitState.HalfOpen, tracker.GetStatus("dsh").State);

        tracker.RecordSuccess("dsh");
        var reset = tracker.GetStatus("dsh");
        Assert.Equal(CircuitState.Closed, reset.State);
        Assert.Equal(0, reset.ConsecutiveFailures);
        Assert.Null(reset.CircuitOpenUntil);
        Assert.Null(reset.LastFailureReason);
    }

    [Fact]
    public void HalfOpenAllowsOnlyOneConcurrentProbeAndAFailedProbeBacksOffLonger()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(), clock);
        Open(tracker, "dsh");
        clock.Now = tracker.GetStatus("dsh").CircuitOpenUntil!.Value;

        var acquired = new bool[2];
        Parallel.For(0, acquired.Length, i => acquired[i] = tracker.TryAcquire("dsh"));

        Assert.Single(acquired, a => a);
        Assert.False(tracker.IsAvailable("dsh"));

        tracker.RecordFailure("dsh", "worker timed out");
        var reopened = tracker.GetStatus("dsh");
        Assert.Equal(CircuitState.Open, reopened.State);
        AssertCooldown(240, clock.Now, reopened.CircuitOpenUntil);
    }

    [Fact]
    public void AnOutcomeThatDoesNotPunishReleasesTheProbe()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(), clock);
        Open(tracker, "dsh");
        clock.Now = tracker.GetStatus("dsh").CircuitOpenUntil!.Value;
        Assert.True(tracker.TryAcquire("dsh"));

        tracker.RecordFailure("dsh", "build failed: CS1002");

        Assert.Equal(CircuitState.HalfOpen, tracker.GetStatus("dsh").State);
        Assert.True(tracker.TryAcquire("dsh"));
    }

    [Fact]
    public void AClockResetInTheReasonOpensTheCircuitUntilThatTimeByTheTrackersClock()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(), clock);
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById("America/Sao_Paulo", out var found) ? found : TimeZoneInfo.Local;

        tracker.RecordFailure("dsh", "Lead failed (exit 1): You've hit your 5-hour limit · resets 11:10pm (America/Sao_Paulo)");

        var until = tracker.GetStatus("dsh").CircuitOpenUntil!.Value;
        Assert.InRange(until - clock.Now, TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        var at = TimeZoneInfo.ConvertTime(until, zone);
        Assert.Equal((23, 10), (at.Hour, at.Minute));
    }

    [Fact]
    public void AProbeThatNeverReportsBackExpires()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(), clock);
        Open(tracker, "dsh");
        clock.Now = tracker.GetStatus("dsh").CircuitOpenUntil!.Value;
        Assert.True(tracker.TryAcquire("dsh"));

        clock.Now = clock.Now.AddSeconds(1799);
        Assert.False(tracker.IsAvailable("dsh"));
        Assert.False(tracker.TryAcquire("dsh"));

        clock.Now = clock.Now.AddSeconds(1);
        Assert.Equal(CircuitState.HalfOpen, tracker.GetStatus("dsh").State);
        Assert.True(tracker.TryAcquire("dsh"));
        Assert.False(tracker.TryAcquire("dsh"));
    }

    [Fact]
    public void AlternatingBrownoutOpensByFailureRate()
    {
        var tracker = Build.WorkerHealthTracker(Settings(), Clock());

        tracker.RecordSuccess("dsh");
        tracker.RecordFailure("dsh", "HTTP 503 service unavailable");
        tracker.RecordSuccess("dsh");
        Assert.True(tracker.IsAvailable("dsh"));
        tracker.RecordFailure("dsh", "HTTP 503 service unavailable");

        Assert.False(tracker.IsAvailable("dsh"));
        Assert.Equal(1, tracker.GetStatus("dsh").ConsecutiveFailures);
    }

    [Fact]
    public void FailuresOutsideTheWindowDoNotCountForTheRate()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(), clock);
        tracker.RecordFailure("dsh", "worker timed out");
        tracker.RecordSuccess("dsh");

        clock.Now = clock.Now.AddMinutes(20);
        tracker.RecordSuccess("dsh");
        tracker.RecordSuccess("dsh");
        tracker.RecordSuccess("dsh");
        tracker.RecordFailure("dsh", "worker timed out");

        Assert.True(tracker.IsAvailable("dsh"));
    }

    [Fact]
    public void RateLimitBlocksEverythingOnTheSameQuotaScopeWithoutOpeningTheCircuit()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(o =>
        {
            o.Workers["alpha"] = new WorkerEntryOptions { QuotaScope = "shared" };
            o.Workers["beta"] = new WorkerEntryOptions { QuotaScope = "shared" };
            o.Workers["gamma"] = new WorkerEntryOptions { QuotaScope = "other" };
        }), clock);

        tracker.RecordFailure("alpha", "HTTP 429 Too Many Requests. Retry-After: 30", "model-a");

        Assert.False(tracker.IsAvailable("alpha", "model-a"));
        Assert.False(tracker.IsAvailable("alpha", "model-b"));
        Assert.False(tracker.IsAvailable("beta"));
        Assert.True(tracker.IsAvailable("gamma"));
        var status = tracker.GetStatus("alpha", "model-a");
        Assert.Equal(CircuitState.Closed, status.State);
        Assert.Equal(clock.Now.AddSeconds(30), status.CircuitOpenUntil);

        clock.Now = clock.Now.AddSeconds(30);
        Assert.True(tracker.IsAvailable("alpha", "model-a"));
        Assert.True(tracker.IsAvailable("beta"));
    }

    [Fact]
    public void QuotaFailureOfAnAccountScopeDoesNotBlockTheOtherScopeOfTheSameSource()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(o =>
        {
            o.Workers["agy-gemini"] = new WorkerEntryOptions { QuotaSource = "antigravity", QuotaScope = "gemini" };
            o.Workers["agy-claude"] = new WorkerEntryOptions { QuotaSource = "antigravity", QuotaScope = "claude" };
            o.Workers["agy-gemini-2"] = new WorkerEntryOptions { QuotaSource = "antigravity", QuotaScope = "gemini" };
            o.Workers["gemini"] = new WorkerEntryOptions { QuotaSource = "gemini", QuotaScope = "gemini" };
            o.Workers["claude"] = new WorkerEntryOptions { QuotaSource = "claude", QuotaScope = "claude" };
        }), clock);

        tracker.RecordFailure("agy-gemini", "HTTP 429 Too Many Requests. Retry-After: 30");

        Assert.False(tracker.IsAvailable("agy-gemini"));
        Assert.False(tracker.IsAvailable("agy-gemini-2"));
        Assert.True(tracker.IsAvailable("gemini"));
        Assert.True(tracker.IsAvailable("agy-claude"));
        Assert.True(tracker.IsAvailable("claude"));

        tracker.RecordFailure("claude", "HTTP 429 Too Many Requests. Retry-After: 30");
        Assert.False(tracker.IsAvailable("claude"));
        Assert.True(tracker.IsAvailable("agy-claude"));

        clock.Now = clock.Now.AddSeconds(60);
        tracker.RecordFailure("agy-claude", "HTTP 429 Too Many Requests. Retry-After: 30");
        Assert.False(tracker.IsAvailable("agy-claude"));
        Assert.True(tracker.IsAvailable("claude"));
        Assert.True(tracker.IsAvailable("gemini"));
    }

    [Fact]
    public void AccountKeysKeepTheirOldFormWithoutBothScopeAndSource()
    {
        static WorkerEntry Entry(string? source, string? scope) => new("w", "", WorkerBilling.Subscription, false, false,
            [], [], 1, source, false, false, false, false, scope);

        Assert.Equal("antigravity/gemini", QuotaScopes.AccountKey(Entry("antigravity", "gemini"), "w"));
        Assert.Equal("gemini", QuotaScopes.AccountKey(Entry(null, "gemini"), "w"));
        Assert.Equal("antigravity", QuotaScopes.AccountKey(Entry("antigravity", null), "w"));
        Assert.Equal("w", QuotaScopes.AccountKey(Entry(null, null), "w"));
    }

    [Fact]
    public void RateLimitsNeverOpenTheCircuitAndUseTheDefaultWait()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(), clock);

        for (var i = 0; i < 6; i++)
            tracker.RecordFailure("dsh", "rate limit exceeded");

        var status = tracker.GetStatus("dsh");
        Assert.Equal(CircuitState.Closed, status.State);
        Assert.Equal(0, status.ConsecutiveFailures);
        Assert.Equal(clock.Now.AddSeconds(60), status.CircuitOpenUntil);
    }

    [Fact]
    public void TransientFailureOfOneModelDoesNotBlockAnother()
    {
        var tracker = Build.WorkerHealthTracker(Settings(), Clock());

        Open(tracker, "antigravity", "model-a");

        Assert.False(tracker.IsAvailable("antigravity", "model-a"));
        Assert.True(tracker.IsAvailable("antigravity", "model-b"));
    }

    [Fact]
    public void RetryAfterPrevailsOverTheBackoffUpToTheCeiling()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(o => o.CircuitBreaker.FailureThreshold = 1), clock);

        tracker.RecordFailure("dsh", "HTTP 503. Retry-After: 600");
        tracker.RecordFailure("codex", "HTTP 503. Retry-After: 86400");

        Assert.Equal(clock.Now.AddSeconds(600), tracker.GetStatus("dsh").CircuitOpenUntil);
        Assert.Equal(clock.Now.AddSeconds(1800), tracker.GetStatus("codex").CircuitOpenUntil);
    }

    [Fact]
    public void AnEmptyAccountKeepsTheWorkerOutForHoursAndLongerEachTimeItIsFoundEmpty()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(), clock);
        var start = clock.Now;

        tracker.RecordFailure("dsh", "QUOTA (402): Insufficient Balance");
        Assert.Equal(start.AddHours(6), tracker.GetStatus("dsh").CircuitOpenUntil);

        tracker.RecordFailure("dsh", "QUOTA (402): Insufficient Balance");
        Assert.Equal(start.AddHours(12), tracker.GetStatus("dsh").CircuitOpenUntil);
        tracker.RecordFailure("dsh", "QUOTA (402): Insufficient Balance");
        tracker.RecordFailure("dsh", "QUOTA (402): Insufficient Balance");
        Assert.Equal(start.AddHours(24), tracker.GetStatus("dsh").CircuitOpenUntil);
        Assert.False(tracker.IsAvailable("dsh"));
    }

    [Theory]
    [InlineData("dsh: insufficient balance")]
    [InlineData("HTTP 402: insufficient balance")]
    [InlineData("You have reached your 5-hour third-party usage limit")]
    [InlineData("Individual quota reached. Resets in 3h20m.")]
    public void Fatal_balance_failure_persists_open_circuit_across_restart(string reason)
    {
        using var dir = new TempDir("capataz-health");
        var file = Path.Combine(dir.Path, "health.json");
        var clock = Clock();
        new WorkerHealthTracker(Settings(), clock, new FileHealthStore(file), new RateLimitTelemetry()).RecordFailure("dsh", reason);

        var restarted = new WorkerHealthTracker(Settings(), clock, new FileHealthStore(file), new RateLimitTelemetry());

        Assert.False(restarted.IsAvailable("dsh"));
        Assert.False(restarted.TryAcquire("dsh"));
    }

    [Fact]
    public void AuthOpeningsSurviveANewInstanceUntilTheyExpireOrClose()
    {
        var directory = Path.Combine(Path.GetTempPath(), "capataz-health-" + Guid.NewGuid().ToString("N"));
        try
        {
            var clock = Clock();
            var store = new FileHealthStore(Path.Combine(directory, "health.json"));
            var first = Build.WorkerHealthTracker(Settings(), clock, store);
            first.RecordFailure("dsh", "QUOTA (402): Insufficient Balance");
            Open(first, "codex");

            var second = Build.WorkerHealthTracker(Settings(), clock, store);
            Assert.False(second.IsAvailable("dsh"));
            Assert.Equal(clock.Now.AddSeconds(21600), second.GetStatus("dsh").CircuitOpenUntil);
            Assert.Equal("QUOTA (402): Insufficient Balance", second.GetStatus("dsh").LastFailureReason);
            Assert.True(second.IsAvailable("codex"));

            clock.Now = clock.Now.AddSeconds(21600);
            Assert.True(Build.WorkerHealthTracker(Settings(), clock, store).IsAvailable("dsh"));

            second.RecordSuccess("dsh");
            Assert.Empty(store.Load());
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("Worker exited with code 1: 401 tests passed, 2 failed")]
    [InlineData("stuck_loop: repeated read")]
    [InlineData("worker_denied: git")]
    public void FailuresThatAreNotAboutTheProviderChangeNothing(string reason)
    {
        var tracker = Build.WorkerHealthTracker(Settings(), Clock());

        for (var i = 0; i < 5; i++)
            tracker.RecordFailure("dsh", reason);

        Assert.True(tracker.IsAvailable("dsh"));
        Assert.Equal(0, tracker.GetStatus("dsh").ConsecutiveFailures);
        Assert.False(WorkerHealthTracker.IsImmediateFailure(reason));
        Assert.False(WorkerHealthTracker.IsHealthFailure(reason, timedOut: false));
    }

    [Fact]
    public void DistinguishesHealthFailuresFromNormalBuildOrCodeFailures()
    {
        Assert.True(WorkerHealthTracker.IsHealthFailure("anything", timedOut: true));
        Assert.True(WorkerHealthTracker.IsHealthFailure("worker error: 429 rate limit", timedOut: false));
        Assert.False(WorkerHealthTracker.IsHealthFailure("build failed: CS1002", timedOut: false));
        Assert.False(WorkerHealthTracker.IsHealthFailure("verification failed (exit 1)", timedOut: false));
        Assert.False(WorkerHealthTracker.IsHealthFailure(null, timedOut: false));
    }

    [Fact]
    public void An_expired_session_opens_the_circuit_for_the_short_login_cooldown()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(), clock);

        tracker.RecordFailure("claude", "advisor: Session expired");

        Assert.False(tracker.IsAvailable("claude"));
        Assert.Equal(clock.Now.AddMinutes(5), tracker.GetStatus("claude").CircuitOpenUntil);
    }

    [Theory]
    [InlineData("QUOTA (402): Insufficient Balance", 21600)]
    [InlineData("dsh: AUTH_FAILED: invalid api key", 1800)]
    [InlineData("HTTP 401 Unauthorized", 1800)]
    public void OpensCircuitImmediatelyOnFatalQuotaOrAuthFailure(string reason, int seconds)
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(), clock);

        tracker.RecordFailure("dsh", reason);

        Assert.False(tracker.IsAvailable("dsh"));
        var status = tracker.GetStatus("dsh");
        Assert.Equal(1, status.ConsecutiveFailures);
        Assert.Equal(clock.Now.AddSeconds(seconds), status.CircuitOpenUntil);
    }
}
