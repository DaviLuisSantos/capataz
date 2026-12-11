using Capataz.Core.Workers;

namespace Capataz.Tests;

public class QuotaSignalParserTests
{
    [Fact]
    public void ClaudeRateLimit_GivesRateLimitedWithRetryAfter()
    {
        var s = QuotaSignalParser.TryParse("""{"type":"system","subtype":"api_retry","error":"rate_limit","error_status":429,"retry_delay_ms":2500,"attempt":1}""");
        Assert.NotNull(s);
        Assert.Equal(FailureClass.RateLimited, s.Class);
        Assert.Equal(TimeSpan.FromMilliseconds(2500), s.RetryAfter);
    }

    [Fact]
    public void ClaudeRateLimit_WithoutDelay_HasNoRetryAfter()
    {
        var s = QuotaSignalParser.TryParse("""{"type":"system","subtype":"api_retry","error_type":"rate_limit"}""");
        Assert.NotNull(s);
        Assert.Equal(FailureClass.RateLimited, s.Class);
        Assert.Null(s.RetryAfter);
    }

    [Theory]
    [InlineData("billing_error")]
    [InlineData("account_on_hold")]
    public void ClaudeBillingAndHold_GiveQuotaExhausted(string category)
    {
        var s = QuotaSignalParser.TryParse("{\"type\":\"system\",\"subtype\":\"api_retry\",\"error\":\"" + category + "\",\"error_status\":402}");
        Assert.NotNull(s);
        Assert.Equal(FailureClass.QuotaExhausted, s.Class);
    }

    [Theory]
    [InlineData("authentication_failed")]
    [InlineData("server_error")]
    public void ClaudeOtherCategories_AreIgnored(string category) =>
        Assert.Null(QuotaSignalParser.TryParse("{\"type\":\"system\",\"subtype\":\"api_retry\",\"error\":\"" + category + "\"}"));

    [Fact]
    public void CodexRateLimitsUpdated_AtFullUsage_GivesQuotaExhaustedWithReset()
    {
        var s = QuotaSignalParser.TryParse("""{"method":"account/rateLimits/updated","params":{"rateLimits":{"primary":{"usedPercent":100,"windowDurationMins":300,"resetsAt":1900000000},"secondary":{"usedPercent":40,"resetsAt":1900600000}}}}""");
        Assert.NotNull(s);
        Assert.Equal(FailureClass.QuotaExhausted, s.Class);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1900000000), s.ResetsAt);
    }

    [Fact]
    public void CodexRateLimitsUpdated_TopLevelWindows_AreRead()
    {
        var s = QuotaSignalParser.TryParse("""{"method":"account/rateLimits/updated","params":{"secondary":{"usedPercent":100.0,"resetsAt":1900600000}}}""");
        Assert.NotNull(s);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1900600000), s.ResetsAt);
    }

    [Fact]
    public void CodexRateLimitsUpdated_BelowFull_IsNull() =>
        Assert.Null(QuotaSignalParser.TryParse("""{"method":"account/rateLimits/updated","params":{"rateLimits":{"primary":{"usedPercent":63,"resetsAt":1900000000}}}}"""));

    [Fact]
    public void CodexRateLimitsUpdated_MissingFields_IsNull()
    {
        Assert.Null(QuotaSignalParser.TryParse("""{"method":"account/rateLimits/updated"}"""));
        Assert.Null(QuotaSignalParser.TryParse("""{"method":"account/rateLimits/updated","params":{}}"""));
    }

    [Fact]
    public void CodexUsageLimitError_GivesQuotaExhausted()
    {
        var s = QuotaSignalParser.TryParse("""{"method":"error","params":{"threadId":"t1","error":{"message":"You've hit your usage limit. Try again later.","codexErrorInfo":"usageLimitExceeded"}}}""");
        Assert.NotNull(s);
        Assert.Equal(FailureClass.QuotaExhausted, s.Class);
    }

    [Fact]
    public void CodexExecErrorEvent_WithQuota_GivesQuotaExhausted()
    {
        var s = QuotaSignalParser.TryParse("""{"type":"error","message":"insufficient_quota: You exceeded your current quota"}""");
        Assert.NotNull(s);
        Assert.Equal(FailureClass.QuotaExhausted, s.Class);
    }

    [Fact]
    public void CodexRateLimitError_GivesRateLimited()
    {
        var s = QuotaSignalParser.TryParse("""{"type":"turn.failed","error":{"message":"Rate limit reached, too many requests"}}""");
        Assert.NotNull(s);
        Assert.Equal(FailureClass.RateLimited, s.Class);
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain text line")]
    [InlineData("{not json")]
    [InlineData("[1,2,3]")]
    [InlineData("""{"type":"assistant","message":{"content":[]}}""")]
    [InlineData("""{"type":"system","subtype":"init"}""")]
    [InlineData("""{"method":"item/completed","params":{"threadId":"t1"}}""")]
    [InlineData("""{"method":"error","params":{"error":{"message":"file not found"}}}""")]
    [InlineData("plain log line")]
    [InlineData("AGY_ERROR: something else broke")]
    [InlineData("""{"state":"ERROR","message":"file not found"}""")]
    public void IrrelevantLines_ReturnNull(string line) => Assert.Null(QuotaSignalParser.TryParse(line));

    [Fact]
    public void AgyText_ThirdPartyQuota_GivesQuotaExhaustedWithRetryAfter()
    {
        var s = QuotaSignalParser.TryParse("AGY_ERROR: ⚠ Third-party quota reached for gemini-3. Resets in 114h59m23s.");
        Assert.NotNull(s);
        Assert.Equal(FailureClass.QuotaExhausted, s.Class);
        Assert.StartsWith("agy: ", s.Reason);
        Assert.Equal(new TimeSpan(114, 59, 23), s.RetryAfter);
        Assert.Null(s.ResetsAt);
    }

    [Fact]
    public void AgyText_QuotaReachedWithoutAgyMarkerNeedsAResetHint()
    {
        var s = QuotaSignalParser.TryParse("Third-party quota reached. Resets in 123h");
        Assert.NotNull(s);
        Assert.Equal(TimeSpan.FromHours(123), s.RetryAfter);

        Assert.Null(QuotaSignalParser.TryParse("the quota reached in this test"));
    }

    [Fact]
    public void AgyJson_StateError_WithQuotaText_GivesQuotaExhausted()
    {
        var s = QuotaSignalParser.TryParse("""{"state":"ERROR","message":"Third-party quota reached. Resets in 30m"}""");
        Assert.NotNull(s);
        Assert.Equal(FailureClass.QuotaExhausted, s.Class);
        Assert.Equal(TimeSpan.FromMinutes(30), s.RetryAfter);
    }

    [Theory]
    [InlineData("Resets in 114h59m23s", 114 * 3600 + 59 * 60 + 23)]
    [InlineData("resets in 123h", 123 * 3600)]
    [InlineData("Resets in 45m", 45 * 60)]
    [InlineData("Resets in 90s", 90)]
    public void ParseResetsIn_ReadsCompactDurations(string text, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), QuotaSignalParser.ParseResetsIn(text));

    [Fact]
    public void ParseResetsIn_IgnoresTextWithoutADuration()
    {
        Assert.Null(QuotaSignalParser.ParseResetsIn("Resets in a while"));
        Assert.Null(QuotaSignalParser.ParseResetsIn(null));
    }
}
