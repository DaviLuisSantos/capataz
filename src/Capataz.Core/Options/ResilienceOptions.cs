namespace Capataz.Core;

public sealed class CircuitBreakerOptions
{
    public bool Enabled { get; set; } = true;
    public int FailureThreshold { get; set; } = 3;

    /// <summary>Base of the exponential cooldown.</summary>
    public int CooldownSeconds { get; set; } = 300;

    /// <summary>Ceiling of the cooldown, and the duration for fatal failures.</summary>
    public int FatalCooldownSeconds { get; set; } = 1800;

    public int WindowSeconds { get; set; } = 900;
    public int MinimumRequests { get; set; } = 4;
    public double FailureRateThreshold { get; set; } = 0.5;
    public int HalfOpenSuccessesToClose { get; set; } = 1;
    public int RateLimitDefaultSeconds { get; set; } = 60;

    /// <summary>
    /// How long a worker whose account has no credit stays out (default 6 hours); it doubles each time the account is
    /// found still empty, up to four times this.
    /// </summary>
    public int OutOfCreditCooldownSeconds { get; set; } = 21600;

    /// <summary>Ceiling of the block for an exhausted quota window (default 5 hours).</summary>
    public int QuotaExhaustedMaxSeconds { get; set; } = 18000;

    /// <summary>Ceiling of the block when the reset is explicit (resetsAt, retryAfter, "Resets in"); default 8 days.</summary>
    public int QuotaKnownResetMaxSeconds { get; set; } = 691200;
}

public sealed class StuckDetectionOptions
{
    public bool Enabled { get; set; } = true;
    /// <summary>Stop on three identical long blocks. Off records only a content-free counter.</summary>
    public bool StopRepeatedText { get; set; }
    public int RepeatToolThreshold { get; set; } = 3;
    public int RepeatOutputThreshold { get; set; } = 3;

    /// <summary>
    /// Seconds without any output, outside a running tool, after which a run is stopped and another worker goes on from
    /// what it left; 0 = never.
    /// </summary>
    public int MaxIdleSeconds { get; set; } = 600;

    /// <summary>0 = off.</summary>
    public int PingPongWindow { get; set; } = 6;
}

/// <summary>
/// Early escalation by trajectory: a run that is not progressing is cancelled before its step limit and goes to the
/// next rung or worker, as a stuck one does. The signals are always recorded (on <c>worker.finished</c>); the rule
/// always runs, in shadow mode while <see cref="EarlyEscalate"/> is off (see <c>capataz stats --trajectory</c>).
/// Thresholds count tool calls. The defaults come from the event history of this project (issue #38).
/// </summary>
public sealed class TrajectoryOptions
{
    /// <summary>Cancel and escalate a run when the rule fires. Off: the rule only records what it would have done.</summary>
    public bool EarlyEscalate { get; set; } = true;

    /// <summary>Tool calls without a file change (from the start or the last change) in a change task; 0 = off.</summary>
    public int MaxCallsWithoutFileChange { get; set; } = 60;

    /// <summary>Tool calls without a file change after which the worker is told, in its session, to edit or say what blocks it; 0 = off.</summary>
    public int NudgeCallsWithoutFileChange { get; set; } = 20;

    /// <summary>The same for a second, firmer notice; 0 = off.</summary>
    public int SecondNudgeCallsWithoutFileChange { get; set; } = 45;

    /// <summary>Edits of one file, with the same tool error after each, that make the worker be told to change approach; 0 = off.</summary>
    public int MaxEditThrashPerFile { get; set; } = 3;

    /// <summary>
    /// Times a worker that ended a change task without changing any file, and without saying why, is sent back in the same
    /// session before the task fails; 0 = off.
    /// </summary>
    public int MaxNoChangeNudges { get; set; } = 2;

    /// <summary>Times one non-edit call (same tool and target) may be made in a run; 0 = off.</summary>
    public int MaxRepeatedCall { get; set; }

    /// <summary>Times the same tool error may be seen in a run; 0 = off.</summary>
    public int MaxRepeatedError { get; set; }
}

public sealed class BudgetOptions
{
    public decimal? MonthlyMoneyUsd { get; set; }
    public int? ClaudeCallsPerDay { get; set; }
    public int? ClaudeCallsPerWeek { get; set; }
    public double WarnFraction { get; set; } = 0.8;
    public string[] MoneyWorkers { get; set; } = ["dsh", "copilot", "gemini"];
    public string[] SubscriptionWorkers { get; set; } = ["codex", "claude"];

    /// <summary>Fraction of a subscription window (0 to 1) after which the worker is treated as exhausted.</summary>
    public double SubscriptionWindowThreshold { get; set; } = 0.95;

    /// <summary>
    /// "off" (default) or "fitted": with "fitted", a Claude run in flight holds the share of the 5h and 7d windows its
    /// tokens are expected to use (token weights fitted by NNLS on <c>worker.finished.quota</c>, see
    /// <c>capataz stats --quota-weights</c>); the budget guard and the router's paced quota count it.
    /// </summary>
    public string QuotaWeights { get; set; } = "off";

    /// <summary>Samples (calls with a quota delta and no concurrent call) below which the token weights are not fitted.</summary>
    public int QuotaWeightsMinSamples { get; set; } = 20;

    public bool QuotaWeightsFitted => string.Equals(QuotaWeights?.Trim(), "fitted", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Settings of the usage display.</summary>
public sealed class UsageOptions
{
    /// <summary>User-defined usage meters, by name.</summary>
    public Dictionary<string, UsageMeterOptions> Meters { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>A user-defined usage meter, read from an HTTP endpoint or a command.</summary>
public sealed class UsageMeterOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Display name; null uses the dictionary key.</summary>
    public string? Name { get; set; }

    /// <summary>Short label; null uses the first 8 characters of the name.</summary>
    public string? Short { get; set; }

    /// <summary>Icon color as "#rrggbb"; anything else counts as "#8a8f98".</summary>
    public string? Color { get; set; }

    /// <summary>"http" or "command".</summary>
    public string Source { get; set; } = "http";

    /// <summary>Endpoint read when <see cref="Source"/> is "http".</summary>
    public string? Url { get; set; }

    /// <summary>Name of the environment variable that holds the API key.</summary>
    public string? ApiKeyVariable { get; set; }

    /// <summary>Request header that carries the key.</summary>
    public string KeyHeader { get; set; } = "Authorization";

    /// <summary>Text placed before the key in the header value.</summary>
    public string KeyPrefix { get; set; } = "Bearer ";

    /// <summary>JSON path of the used percentage, 0 to 100.</summary>
    public string? UsedPercentPath { get; set; }

    /// <summary>JSON path of the amount used.</summary>
    public string? UsedPath { get; set; }

    /// <summary>JSON path of the limit.</summary>
    public string? LimitPath { get; set; }

    /// <summary>Fixed limit, used when <see cref="LimitPath"/> gives nothing.</summary>
    public decimal? Limit { get; set; }

    /// <summary>JSON path of the remaining amount.</summary>
    public string? RemainingPath { get; set; }

    /// <summary>JSON path of the reset time: ISO 8601, or Unix seconds or milliseconds.</summary>
    public string? ResetsAtPath { get; set; }

    /// <summary>Label of the usage window; null shows "Uso".</summary>
    public string? WindowLabel { get; set; }

    /// <summary>ISO currency code, or "" for a plain number.</summary>
    public string Currency { get; set; } = "";

    /// <summary>Program run when <see cref="Source"/> is "command".</summary>
    public string? Executable { get; set; }

    /// <summary>Arguments passed to <see cref="Executable"/>.</summary>
    public List<string> Arguments { get; set; } = [];

    /// <summary>Seconds between reads; below 60 counts as 60.</summary>
    public int RefreshSeconds { get; set; } = 300;

    /// <summary>Timeout of one read in seconds, clamped to 1..120.</summary>
    public int TimeoutSeconds { get; set; } = 30;
}

/// <summary>Price per million tokens in USD, with a multiplier during peak windows.</summary>
public sealed class ModelPrice
{
    public decimal CachedInputPerMillion { get; set; } = 0.003m;
    public decimal InputPerMillion { get; set; } = 0.15m;
    public decimal OutputPerMillion { get; set; } = 0.60m;
    public decimal PeakMultiplier { get; set; } = 2m;

    /// <summary>"HH:mm-HH:mm" windows in UTC.</summary>
    public string[] PeakWindowsUtc { get; set; } = ["01:00-04:00", "06:00-10:00"];

    public DayOfWeek[] PeakDays { get; set; } =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];
}
