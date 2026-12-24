using Capataz.Core;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public sealed class FailureClassifierTests
{
    [Theory]
    [InlineData("verification failed: 401 tests passed, 1 failed")]
    [InlineData("test output: 429 assertions, 503 ms")]
    [InlineData("build failed: error at line 402, column 403")]
    [InlineData("build failed: CS1002")]
    public void Loose_numbers_in_user_output_do_not_punish_the_provider(string reason)
    {
        var failure = FailureClassifier.Classify(reason);

        Assert.Equal(FailureClass.UserCodeFailure, failure.Class);
        Assert.False(FailureClassifier.PunishesHealth(failure.Class));
    }

    [Theory]
    [InlineData("HTTP 401", FailureClass.ProviderAuthOrBilling)]
    [InlineData("HTTP/1.1 403 Forbidden", FailureClass.ProviderAuthOrBilling)]
    [InlineData("request failed with status: 402", FailureClass.ProviderAuthOrBilling)]
    [InlineData("Insufficient Balance", FailureClass.QuotaExhausted)]
    [InlineData("429 insufficient_quota", FailureClass.QuotaExhausted)]
    [InlineData("codex was not found on PATH", FailureClass.ProviderAuthOrBilling)]
    [InlineData("QUOTA (429): try later", FailureClass.RateLimited)]
    [InlineData("worker error: 429 rate limit", FailureClass.RateLimited)]
    [InlineData("error code: 503", FailureClass.TransientInfra)]
    [InlineData("the model is overloaded", FailureClass.TransientInfra)]
    [InlineData("connect ECONNREFUSED 127.0.0.1", FailureClass.TransientInfra)]
    [InlineData("worker timed out after 900s", FailureClass.TransientInfra)]
    [InlineData("worker error: process exited", FailureClass.TransientInfra)]
    [InlineData("no worker output for 300s", FailureClass.TransientInfra)]
    [InlineData("gemini timed out after 300s", FailureClass.TransientInfra)]
    [InlineData("gemini failed: connection reset", FailureClass.TransientInfra)]
    [InlineData("openrouter timed out after 300s", FailureClass.TransientInfra)]
    [InlineData("openrouter: no model available; last error: openrouter timed out after 60s (x)", FailureClass.TransientInfra)]
    [InlineData("Lead timed out after 300s.", FailureClass.TransientInfra)]
    [InlineData("gemini free quota blocked: gemini daily free quota exhausted", FailureClass.QuotaExhausted)]
    [InlineData("gemini free quota blocked: gemini free quota cooldown", FailureClass.RateLimited)]
    [InlineData("openrouter limit of 20 requests per minute reached", FailureClass.RateLimited)]
    [InlineData("build failed: test gemini timed out after 3s", FailureClass.UserCodeFailure)]
    [InlineData("context_length_exceeded", FailureClass.ContextOverflow)]
    [InlineData("Prompt is too long", FailureClass.ContextOverflow)]
    [InlineData("stuck_loop: repeated read", FailureClass.StuckOrMaxSteps)]
    [InlineData("max_steps: step limit reached", FailureClass.StuckOrMaxSteps)]
    [InlineData("worker_denied: unauthorized command", FailureClass.PermissionDenied)]
    [InlineData(WorkerFailures.NoChangesWarning, FailureClass.NoChanges)]
    [InlineData(null, FailureClass.None)]
    [InlineData("  ", FailureClass.None)]
    public void Classifies_the_reason(string? reason, FailureClass expected) =>
        Assert.Equal(expected, FailureClassifier.Classify(reason).Class);

    [Theory]
    [InlineData("Lead failed (exit 1): You've hit your 5-hour limit · resets 11:10pm (America/Sao_Paulo)", FailureClass.QuotaExhausted)]
    [InlineData("Lead failed (exit 1): You've hit your 5-hour limit · resets 3am (America/Sao_Paulo)", FailureClass.QuotaExhausted)]
    [InlineData("You've hit your weekly limit", FailureClass.QuotaExhausted)]
    [InlineData("gemini HTTP 402: Your prepayment credits are depleted. Please go to AI Studio at https://aistudio.google.com/projects to manage your project and billing.", FailureClass.QuotaExhausted)]
    [InlineData("gemini HTTP 429: Your credits are depleted.", FailureClass.QuotaExhausted)]
    [InlineData("HTTP 402: not enough credit on this account", FailureClass.QuotaExhausted)]
    [InlineData("opencode: UnknownError: Unexpected server error. Check server logs for details.", FailureClass.TransientInfra)]
    [InlineData("Lead failed (exit 1): something unexpected", FailureClass.TransientInfra)]
    [InlineData("Lead failed (exit 1): HTTP 401 Unauthorized", FailureClass.ProviderAuthOrBilling)]
    [InlineData("build failed: error CS0402: invalid constraint, 429 warnings", FailureClass.UserCodeFailure)]
    public void Classifies_the_messages_of_real_runs(string reason, FailureClass expected) =>
        Assert.Equal(expected, FailureClassifier.Classify(reason).Class);

    [Theory]
    [InlineData("resets 11:10pm (America/Sao_Paulo)", 23, 10)]
    [InlineData("resets 3am (America/Sao_Paulo)", 3, 0)]
    [InlineData("resets 11:10pm", 23, 10)]
    public void Reads_the_clock_time_of_a_reset_as_its_next_occurrence(string reset, int hour, int minute)
    {
        // The same resolution as the code: with invariant globalization Windows falls back to the local zone.
        var zone = reset.Contains('(') && TimeZoneInfo.TryFindSystemTimeZoneById("America/Sao_Paulo", out var found)
            ? found : TimeZoneInfo.Local;
        var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

        var wait = FailureClassifier.ParseRetryAfter($"Lead failed (exit 1): You've hit your 5-hour limit · {reset}", now);

        Assert.InRange(wait!.Value, TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        var at = TimeZoneInfo.ConvertTime(now + wait.Value, zone);
        Assert.Equal((hour, minute), (at.Hour, at.Minute));
    }

    [Theory]
    [InlineData("Login expired")]
    [InlineData("Please login to continue")]
    [InlineData("Not signed in. Please log in")]
    [InlineData("Your session expired")]
    [InlineData("API Error: OAuth token expired")]
    [InlineData("re-authenticate your profile")]
    public void A_request_to_sign_in_again_is_an_auth_failure(string reason)
    {
        Assert.True(WorkerFailures.SaysLoginExpired(reason));
        Assert.Equal(FailureClass.ProviderAuthOrBilling, FailureClassifier.Classify(reason).Class);
    }

    [Theory]
    [InlineData("build failed: Assert.Equal() Failure: token expired")]
    [InlineData("verification failed: login page says please log in")]
    [InlineData("No conversation found with session ID abc: session expired")]
    public void The_users_output_and_an_unusable_session_are_not_a_login_failure(string reason)
    {
        Assert.False(WorkerFailures.SaysLoginExpired(reason));
        Assert.False(FailureClassifier.PunishesHealth(FailureClassifier.Classify(reason).Class));
    }

    [Fact]
    public void A_timeout_is_transient_even_without_a_reason()
    {
        Assert.Equal(FailureClass.TransientInfra, FailureClassifier.Classify(null, timedOut: true).Class);
        Assert.Equal(FailureClass.TransientInfra, FailureClassifier.Classify("anything", timedOut: true).Class);
    }

    [Fact]
    public void The_text_of_a_denied_request_does_not_change_the_class() =>
        Assert.Equal(FailureClass.PermissionDenied, FailureClassifier.Classify(
            "worker_denied: ACP worker requested permission outside worktree or unsafe command: execute grep \"rate limit\" app.log").Class);

    [Fact]
    public void Only_provider_failures_punish_health()
    {
        var punished = Enum.GetValues<FailureClass>().Where(FailureClassifier.PunishesHealth);

        Assert.Equal([FailureClass.RateLimited, FailureClass.TransientInfra, FailureClass.ProviderAuthOrBilling], punished);
    }

    private const string GeminiPerMinute =
        "worker_denied: Gemini API HTTP 429 (TooManyRequests): ... You exceeded your current quota, please check your plan and billing details ... "
        + "Quota exceeded for metric: ...paid_tier_input_token_count, limit: 2000000 ... input tokens per minute limit exceeded.";

    [Fact]
    public void A_per_minute_429_is_a_short_rate_limit()
    {
        var withRetry = FailureClassifier.Classify(GeminiPerMinute + " Please retry in 21s.");
        Assert.Equal(FailureClass.RateLimited, withRetry.Class);
        Assert.Equal(TimeSpan.FromSeconds(21), withRetry.RetryAfter);

        var without = FailureClassifier.Classify(GeminiPerMinute);
        Assert.Equal(FailureClass.RateLimited, without.Class);
        Assert.Null(without.RetryAfter);

        Assert.Equal(FailureClass.QuotaExhausted,
            FailureClassifier.Classify("HTTP 429: You exceeded your current quota, please check your plan").Class);
        Assert.Equal(FailureClass.RateLimited,
            FailureClassifier.Classify("gemini HTTP 429: You exceeded your current quota, please check your plan and billing details. (per minute rate limit)").Class);
        Assert.Equal(FailureClass.RateLimited,
            FailureClassifier.Classify("HTTP 429: please check your billing details").Class);
        Assert.Equal(TimeSpan.FromSeconds(21.5), FailureClassifier.ParseRetryAfter("retry in 21.5s"));
    }

    [Fact]
    public void Reads_retry_after()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), FailureClassifier.ParseRetryAfter("Retry-After: 30"));
        Assert.Equal(TimeSpan.FromMilliseconds(1500), FailureClassifier.ParseRetryAfter("retry-after-ms: 1500"));
        Assert.Null(FailureClassifier.ParseRetryAfter("rate limit, retry later"));
        Assert.Null(FailureClassifier.ParseRetryAfter("Retry-After: 99999999999999999999"));

        var date = DateTimeOffset.UtcNow.AddHours(1).ToString("r", System.Globalization.CultureInfo.InvariantCulture);
        var wait = FailureClassifier.ParseRetryAfter($"Retry-After: {date}");
        Assert.InRange(wait!.Value, TimeSpan.FromMinutes(55), TimeSpan.FromMinutes(61));

        Assert.Equal(TimeSpan.FromSeconds(7), FailureClassifier.Classify("HTTP 429; Retry-After: 7").RetryAfter);
    }

    [Fact]
    public void Classifies_third_party_quota_reached_and_parses_resets_in()
    {
        var failure = FailureClassifier.Classify(
            "⚠ Third-party quota reached. Please switch to Gemini models or upgrade your subscription to increase your limits. Resets in 114h59m23s.");

        Assert.Equal(FailureClass.QuotaExhausted, failure.Class);
        Assert.Equal(new TimeSpan(114, 59, 23), failure.RetryAfter);
    }

    [Theory]
    [InlineData("worker_denied: Gemini API HTTP 429 (TooManyRequests): slow down", FailureClass.RateLimited)]
    [InlineData("worker_denied: Gemini API HTTP 401 (Unauthorized): bad key", FailureClass.ProviderAuthOrBilling)]
    [InlineData("worker_denied: Gemini worker error: connection refused", FailureClass.TransientInfra)]
    [InlineData("worker_denied: permission check failed", FailureClass.PermissionDenied)]
    [InlineData("worker_denied", FailureClass.PermissionDenied)]
    public void Worker_denied_wraps_a_provider_error_and_keeps_its_class(string reason, FailureClass expected) =>
        Assert.Equal(expected, FailureClassifier.Classify(reason).Class);

    [Fact]
    public void Worker_denied_with_a_quota_notice_is_quota_with_the_reset_time()
    {
        var failure = FailureClassifier.Classify(
            "worker_denied: ⚠ Third-party quota reached. Please switch to Gemini models. Resets in 114h59m23s.");

        Assert.Equal(FailureClass.QuotaExhausted, failure.Class);
        Assert.InRange(failure.RetryAfter!.Value, TimeSpan.FromHours(114), TimeSpan.FromHours(116));
    }

    [Fact]
    public void Parses_resets_in_with_hours_only_or_minutes_only()
    {
        Assert.Equal(TimeSpan.FromHours(123), FailureClassifier.ParseRetryAfter("quota reached. Resets in 123h"));
        Assert.Equal(TimeSpan.FromMinutes(45), FailureClassifier.ParseRetryAfter("quota reached. Resets in 45m."));
        Assert.Equal(new TimeSpan(114, 59, 23), FailureClassifier.ParseRetryAfter("Resets in 114h59m23s."));
    }

    [Fact]
    public void Model_family_comes_from_the_model_then_the_entry()
    {
        var options = new CapatazOptions();
        var codex = WorkerDefaults.Resolve("codex", options);
        var other = WorkerDefaults.Resolve("Antigravity", options);

        Assert.Equal("openai", ModelFamilies.Of(codex, null));
        Assert.Equal("anthropic", ModelFamilies.Of(codex, "Opus"));
        Assert.Equal("google", ModelFamilies.Of(other, "gemini-4"));
        Assert.Equal("antigravity", ModelFamilies.Of(other, "unknown-model"));
    }

    [Fact]
    public void Configured_family_and_context_override_the_default()
    {
        var options = new CapatazOptions();
        options.Workers["dsh"] = new WorkerEntryOptions { ModelFamily = "qwen", MaxContextTokens = 1000 };

        var entry = WorkerDefaults.Resolve("dsh", options);

        Assert.Equal("qwen", entry.ModelFamily);
        Assert.Equal(1000, entry.MaxContextTokens);
    }
}
