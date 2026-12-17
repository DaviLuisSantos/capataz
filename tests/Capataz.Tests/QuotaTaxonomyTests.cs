using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class QuotaTaxonomyTests
{
    private sealed class FakeTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static FakeTime Clock() => new(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));

    private static IOptions<CapatazOptions> Settings(Action<CapatazOptions>? configure = null)
    {
        var options = new CapatazOptions
        {
            CircuitBreaker = new CircuitBreakerOptions
            {
                Enabled = true, FailureThreshold = 3, CooldownSeconds = 120, FatalCooldownSeconds = 1800,
                QuotaExhaustedMaxSeconds = 18000,
            },
        };
        configure?.Invoke(options);
        return Options.Create(options);
    }

    [Theory]
    [InlineData("billing_error")]
    [InlineData("account_on_hold")]
    [InlineData("enforced_spend_limit_reached")]
    [InlineData("You have hit your spend limit for this month")]
    [InlineData("Insufficient Balance")]
    [InlineData("QUOTA (402): Insufficient Balance")]
    [InlineData("conta sem saldo")]
    [InlineData(WorkerFailures.OutOfCredit)]
    [InlineData("429 insufficient_quota")]
    public void Exhausted_balance_or_spend_cap_is_a_quota_failure(string reason)
    {
        var failure = FailureClassifier.Classify(reason);

        Assert.Equal(FailureClass.QuotaExhausted, failure.Class);
        Assert.Null(failure.RetryAfter);
    }

    [Theory]
    [InlineData("HTTP 401 Unauthorized")]
    [InlineData("HTTP/1.1 403 Forbidden")]
    [InlineData("invalid api key")]
    [InlineData("dsh: AUTH_FAILED")]
    [InlineData("codex was not found on PATH")]
    public void Auth_failures_stay_provider_auth_or_billing(string reason) =>
        Assert.Equal(FailureClass.ProviderAuthOrBilling, FailureClassifier.Classify(reason).Class);

    [Fact]
    public void A_429_with_an_enforced_spend_limit_and_no_retry_after_is_quota_not_a_rate_limit()
    {
        Assert.Equal(FailureClass.QuotaExhausted, FailureClassifier.Classify("HTTP 429 enforced_spend_limit").Class);
        Assert.Equal(FailureClass.RateLimited,
            FailureClassifier.Classify("HTTP 429 enforced_spend_limit; Retry-After: 30").Class);
        Assert.Equal(FailureClass.RateLimited, FailureClassifier.Classify("HTTP 429 too many requests").Class);
    }

    [Fact]
    public void Quota_does_not_punish_the_model_health()
    {
        Assert.False(FailureClassifier.PunishesHealth(FailureClass.QuotaExhausted));
        Assert.False(WorkerHealthTracker.IsHealthFailure("Insufficient Balance", timedOut: false));
        Assert.True(WorkerHealthTracker.IsImmediateFailure("Insufficient Balance"));
    }

    [Fact]
    public void A_quota_failure_opens_the_account_circuit_for_the_fatal_cooldown_without_a_reset()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(), clock);

        tracker.RecordFailure("dsh", "billing_error: no credit");

        var status = tracker.GetStatus("dsh");
        Assert.False(tracker.IsAvailable("dsh"));
        Assert.Equal(CircuitState.Open, status.State);
        Assert.Equal(1, status.ConsecutiveFailures);
        Assert.Equal(clock.Now.AddSeconds(1800), status.CircuitOpenUntil);
    }

    [Fact]
    public void A_quota_failure_waits_for_the_nearest_reset_of_the_telemetry()
    {
        var clock = Clock();
        var telemetry = new RateLimitTelemetry();
        telemetry.Report(new RateLimitSnapshot("codex", 1.0, 0.4, clock.Now.AddHours(2), clock.Now.AddDays(3), clock.Now));
        var tracker = Build.WorkerHealthTracker(Settings(), clock, telemetry: telemetry);

        tracker.RecordFailure("codex", "enforced_spend_limit_reached");

        Assert.False(tracker.IsAvailable("codex"));
        Assert.Equal(clock.Now.AddHours(2), tracker.GetStatus("codex").CircuitOpenUntil);

        clock.Now = clock.Now.AddHours(2);
        Assert.True(tracker.IsAvailable("codex"));
    }

    [Fact]
    public void A_known_reset_beyond_five_hours_is_kept_up_to_the_known_reset_ceiling()
    {
        var clock = Clock();
        var telemetry = new RateLimitTelemetry();
        telemetry.Report(new RateLimitSnapshot("codex", 0.5, 1.0, null, clock.Now.AddDays(3), clock.Now));
        var tracker = Build.WorkerHealthTracker(Settings(), clock, telemetry: telemetry);

        tracker.RecordFailure("codex", "billing_error");

        Assert.Equal(clock.Now.AddDays(3), tracker.GetStatus("codex").CircuitOpenUntil);
    }

    [Fact]
    public void A_quota_signal_opens_until_its_reset_and_is_shared_by_the_scope()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(), clock);
        var resets = clock.Now.AddHours(4);

        tracker.RecordQuotaSignal("codex", new QuotaFailureSignal(FailureClass.QuotaExhausted, "codex: usage window at 100%", null, resets));

        Assert.False(tracker.IsAvailable("codex"));
        Assert.False(tracker.IsAvailable("codex", "gpt-x"));
        Assert.Equal(resets, tracker.GetStatus("codex").CircuitOpenUntil);
        Assert.True(tracker.IsAvailable("dsh"));
    }

    [Fact]
    public void A_quota_signal_without_reset_uses_the_retry_after_then_the_fatal_cooldown()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(), clock);

        tracker.RecordQuotaSignal("dsh", new QuotaFailureSignal(FailureClass.QuotaExhausted, "a", TimeSpan.FromMinutes(10), null));
        Assert.Equal(clock.Now.AddMinutes(10), tracker.GetStatus("dsh").CircuitOpenUntil);

        tracker.RecordQuotaSignal("codex", new QuotaFailureSignal(FailureClass.QuotaExhausted, "b", null, null));
        Assert.Equal(clock.Now.AddSeconds(1800), tracker.GetStatus("codex").CircuitOpenUntil);
    }

    [Fact]
    public void An_explicit_reset_of_115_hours_blocks_for_115_hours_not_for_the_5h_ceiling()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(), clock);
        var resets = clock.Now.AddHours(115);

        tracker.RecordQuotaSignal("codex", new QuotaFailureSignal(FailureClass.QuotaExhausted, "codex: weekly", null, resets));
        Assert.Equal(resets, tracker.GetStatus("codex").CircuitOpenUntil);

        tracker.RecordQuotaSignal("dsh", new QuotaFailureSignal(FailureClass.QuotaExhausted, "dsh: weekly", TimeSpan.FromHours(115), null));
        Assert.Equal(clock.Now.AddHours(115), tracker.GetStatus("dsh").CircuitOpenUntil);
    }

    [Fact]
    public void An_explicit_reset_is_capped_by_the_known_reset_ceiling_and_an_unknown_one_keeps_the_5h_ceiling()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(o => o.CircuitBreaker.QuotaKnownResetMaxSeconds = 86400), clock);

        tracker.RecordQuotaSignal("codex", new QuotaFailureSignal(FailureClass.QuotaExhausted, "codex", TimeSpan.FromDays(3), null));
        Assert.Equal(clock.Now.AddDays(1), tracker.GetStatus("codex").CircuitOpenUntil);

        // Unknown reset: the fatal cooldown (30 min), never beyond the 5h ceiling.
        tracker.RecordQuotaSignal("dsh", new QuotaFailureSignal(FailureClass.QuotaExhausted, "dsh", null, null));
        Assert.Equal(clock.Now.AddSeconds(1800), tracker.GetStatus("dsh").CircuitOpenUntil);
    }

    [Fact]
    public void A_failure_reason_with_resets_in_opens_the_circuit_for_that_time()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(), clock);

        tracker.RecordFailure("agy", "Third-party quota reached. Resets in 114h59m23s.");

        Assert.False(tracker.IsAvailable("agy"));
        Assert.Equal(clock.Now + new TimeSpan(114, 59, 23), tracker.GetStatus("agy").CircuitOpenUntil);
    }

    [Fact]
    public void A_rate_limit_signal_only_throttles_and_other_classes_are_ignored()
    {
        var clock = Clock();
        var tracker = Build.WorkerHealthTracker(Settings(), clock);

        tracker.RecordQuotaSignal("dsh", new QuotaFailureSignal(FailureClass.TransientInfra, "x", null, null));
        tracker.RecordQuotaSignal("dsh", new QuotaFailureSignal(FailureClass.ProviderAuthOrBilling, "x", null, null));
        Assert.True(tracker.IsAvailable("dsh"));

        tracker.RecordQuotaSignal("dsh", new QuotaFailureSignal(FailureClass.RateLimited, "rate_limit", TimeSpan.FromSeconds(30), null));

        var status = tracker.GetStatus("dsh");
        Assert.False(tracker.IsAvailable("dsh"));
        Assert.Equal(clock.Now.AddSeconds(30), status.CircuitOpenUntil);
        Assert.Equal(0, status.ConsecutiveFailures);

        clock.Now = clock.Now.AddSeconds(30);
        Assert.True(tracker.IsAvailable("dsh"));
    }

    [Fact]
    public void A_quota_opening_survives_a_restart_like_the_other_fatal_ones()
    {
        var directory = Path.Combine(Path.GetTempPath(), "capataz-quota-" + Guid.NewGuid().ToString("N"));
        try
        {
            var clock = Clock();
            var store = new FileHealthStore(Path.Combine(directory, "health.json"));
            var first = Build.WorkerHealthTracker(Settings(), clock, store);
            first.RecordQuotaSignal("codex", new QuotaFailureSignal(FailureClass.QuotaExhausted, "codex: usage window at 100%", null, clock.Now.AddHours(3)));

            var second = Build.WorkerHealthTracker(Settings(), clock, store);

            Assert.False(second.IsAvailable("codex"));
            Assert.Equal(clock.Now.AddHours(3), second.GetStatus("codex").CircuitOpenUntil);

            second.RecordSuccess("codex");
            clock.Now = clock.Now.AddHours(3);
            second.RecordSuccess("codex");
            Assert.Empty(store.Load());
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }
}
