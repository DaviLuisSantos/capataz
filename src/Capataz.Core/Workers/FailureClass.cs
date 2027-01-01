using System.Globalization;
using System.Text.RegularExpressions;

namespace Capataz.Core.Workers;

public enum FailureClass
{
    None, UserCodeFailure, StuckOrMaxSteps, NoChanges, PermissionDenied, ContextOverflow,
    RateLimited, TransientInfra, ProviderAuthOrBilling, InvalidRequest,
    /// <summary>The subscription window or credit is used up until it renews (hours), unlike a short rate limit.</summary>
    QuotaExhausted,
}

public sealed record ClassifiedFailure(FailureClass Class, TimeSpan? RetryAfter = null);

/// <summary>
/// Turns the failure reason of a run into a class. HTTP statuses count only next to a marker ("HTTP", "status", "code",
/// "QUOTA ("), never as a loose number: build and test output is full of those.
/// </summary>
public static partial class FailureClassifier
{
    private static readonly string[] AuthOrBilling =
        ["billing", "invalid api key", "auth_failed", "unauthorized", "not found on PATH",
            // GitHub Copilot CLI refusing a session without sign-in.
            "copilot login", "not authenticated", "authentication required"];

    /// <summary>The account's balance, spend cap or subscription window is used up: it comes back by itself or by a top-up, not by retrying.</summary>
    private static readonly string[] Quota =
    [
        "billing_error", "account_on_hold", "enforced_spend_limit_reached", "spend limit",
        "insufficient balance", "sem saldo", WorkerFailures.OutOfCredit,
        // GitHub Copilot: the weekly usage limit and a plan budget used up ("Plan: 100% used").
        "weekly rate limit", "100% used",
        // Antigravity ACP / CLI quota notices.
        "quota reached", "quota exceeded", "usage limit", "hit your limit",
        // OpenRouter: the allowance of the free models is used up.
        "free-models-per-day", "rate limit exceeded: free",
        // Capataz's own count of the free tiers (FreeQuotaTracker).
        "daily free quota exhausted", "daily free limit reached",
    ];

    /// <summary>
    /// A run stopped by its own cost cap (<c>--max-budget-usd</c>): a limit Capataz set on that run, like a step limit,
    /// not the account's billing or quota. Checked before <see cref="Quota"/> and <see cref="AuthOrBilling"/>.
    /// </summary>
    private static readonly string[] PerRunCap =
        ["error_max_budget_usd", "reached maximum budget", "exceeded usd budget", "per-run budget cap"];

    private static readonly string[] Overflow = ["context_length_exceeded", "context window", "prompt is too long"];

    /// <summary>The per-minute gates of Capataz itself (FreeQuotaTracker, OpenRouterClient): they clear in about a minute.</summary>
    private static readonly string[] ShortGate =
        ["free quota cooldown", "free requests-per-minute limit", "free tokens-per-minute limit", "requests per minute reached"];

    /// <summary>
    /// How the API clients and the leads report a provider that did not answer. Only as the start of the reason: a build
    /// or test output may quote them.
    /// </summary>
    private static readonly string[] ProviderDown =
    [
        "gemini timed out", "gemini failed:", "gemini returned", "gemini api timed out",
        "openrouter timed out", "openrouter failed", "openrouter returned", "openrouter: no model available",
        "lead timed out", "lead failed:",
        // Everything FreeHttpWorker says of a run is about its models, never about the code.
        "free-http",
    ];

    private static readonly string[] Transient =
        ["overloaded", "service unavailable", "econnrefused", "connection refused", "unexpected server error"];

    /// <summary>A lead whose process ended with an error: the class is the one of the text that follows.</summary>
    [GeneratedRegex(@"^Lead failed \(exit -?\d+\):\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeadExit();

    /// <summary>"You've hit your 5-hour limit", "hit your weekly limit" and the like.</summary>
    [GeneratedRegex(@"\bhit your (?:[^\s.,;:!?·]+ ){0,4}limit\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HitLimit();

    /// <summary>What makes a 402 an empty account rather than a refused one.</summary>
    [GeneratedRegex(@"credit|crédit|balance|saldo|prepay", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MoneyWords();

    /// <summary>Clock time of a reset: "resets 11:10pm (America/Sao_Paulo)" or "resets 3am".</summary>
    [GeneratedRegex(@"\bresets\s+(?:at\s+)?(?<hour>\d{1,2})(?::(?<minute>\d{2}))?\s*(?<half>am|pm)\b(?:\s*\((?<zone>[^)\r\n]+)\))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ResetsAtClock();

    [GeneratedRegex(@"\b(?:HTTP/?[\d.]*\s+|status[:=\s]+|QUOTA\s*\(|code[:=\s]+)(401|402|403|429|5\d\d)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HttpStatus();

    /// <summary>GitHub Copilot: the account cannot use the model it was given or picked.</summary>
    [GeneratedRegex(@"\bmodel\s+""?[\w.:/-]+""?\s+is not available", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ModelNotAvailable();

    [GeneratedRegex(@"\bretry-after-ms[""']?\s*[:=]\s*[""']?(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RetryAfterMs();

    [GeneratedRegex(@"\bretry-after[""']?\s*[:=]\s*[""']?(\d+(?:\.\d+)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RetryAfterSeconds();

    /// <summary>Google style: "Please retry in 21s." or "retry in 21.5s".</summary>
    [GeneratedRegex(@"\bretry\s+in\s+(\d+(?:\.\d+)?)\s*s\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RetryInSeconds();

    [GeneratedRegex(@"\bretry-after[""']?\s*[:=]\s*[""']?([A-Z]{3}, \d{2} [A-Z]{3} \d{4} \d{2}:\d{2}:\d{2} GMT)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RetryAfterDate();

    [GeneratedRegex(@"\bresets\s+in\s+(?:(\d+)\s*h)?\s*(?:(\d+)\s*m)?\s*(?:(\d+)\s*s)?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ResetsIn();

    public static ClassifiedFailure Classify(string? reason, bool timedOut = false)
    {
        var failure = ClassOf(reason, timedOut);
        var retry = PunishesHealth(failure) || failure == FailureClass.QuotaExhausted
            ? ParseRetryAfter(reason)
            : null;
        return new ClassifiedFailure(failure, retry);
    }

    /// <summary>
    /// <see cref="FailureClass.QuotaExhausted"/> is not here: it belongs to the account, not to the model, and the
    /// circuit breaker opens it through its own path.
    /// </summary>
    public static bool PunishesHealth(FailureClass c) =>
        c is FailureClass.RateLimited or FailureClass.TransientInfra or FailureClass.ProviderAuthOrBilling;

    /// <summary>A quota or a rate limit, which comes back by itself; an account without credit does not.</summary>
    public static bool ComesBack(string? reason) =>
        reason is not null
        && Classify(reason).Class is FailureClass.QuotaExhausted or FailureClass.RateLimited
        && (ParseRetryAfter(reason) is not null
            || (FailureCategoryClassifier.Classify(reason) != FailureCategory.Credits
                && !reason.Contains("insufficient", StringComparison.OrdinalIgnoreCase)));

    /// <summary>"Retry-After: 30", "retry-after-ms: 1500" or an HTTP date; null when there is none.</summary>
    public static TimeSpan? ParseRetryAfter(string? text) => ParseRetryAfter(text, DateTimeOffset.UtcNow);

    /// <summary>Same, counting the dates and clock times of the text from <paramref name="now"/>.</summary>
    public static TimeSpan? ParseRetryAfter(string? text, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        if (RetryAfterMs().Match(text) is { Success: true } ms)
            return Bounded(ms.Groups[1].Value, 0.001);
        if (RetryAfterSeconds().Match(text) is { Success: true } seconds)
            return Bounded(seconds.Groups[1].Value, 1);
        if (RetryInSeconds().Match(text) is { Success: true } retryIn)
            return Bounded(retryIn.Groups[1].Value, 1);

        if (RetryAfterDate().Match(text) is { Success: true } date
            && DateTimeOffset.TryParseExact(date.Groups[1].Value, "r", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var at))
        {
            var wait = at - now;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }

        if (ResetsIn().Match(text) is { Success: true } resets
            && (resets.Groups[1].Success || resets.Groups[2].Success || resets.Groups[3].Success))
        {
            var hours = resets.Groups[1].Success ? double.Parse(resets.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            var mins = resets.Groups[2].Success ? double.Parse(resets.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            var secs = resets.Groups[3].Success ? double.Parse(resets.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
            var totalSeconds = hours * 3600 + mins * 60 + secs;
            if (totalSeconds > 0)
                return Bounded(totalSeconds.ToString(CultureInfo.InvariantCulture), 1);
        }

        return ResetsAtClock().Match(text) is { Success: true } clock ? UntilClockTime(clock, now) : null;
    }

    /// <summary>The wait until the next time the clock shows the time of <paramref name="match"/>; null when it is not one.</summary>
    private static TimeSpan? UntilClockTime(Match match, DateTimeOffset now)
    {
        var hour = int.Parse(match.Groups["hour"].Value, CultureInfo.InvariantCulture);
        var minute = match.Groups["minute"].Success
            ? int.Parse(match.Groups["minute"].Value, CultureInfo.InvariantCulture)
            : 0;
        if (hour is < 1 or > 12 || minute > 59)
            return null;
        hour = hour % 12 + (match.Groups["half"].Value.Equals("pm", StringComparison.OrdinalIgnoreCase) ? 12 : 0);

        // The server runs with invariant globalization, which cannot resolve IANA names on Windows. The CLIs print this
        // machine's zone, so the local one is the same.
        if (!match.Groups["zone"].Success
            || !TimeZoneInfo.TryFindSystemTimeZoneById(match.Groups["zone"].Value.Trim(), out var zone))
            zone = TimeZoneInfo.Local;

        var local = TimeZoneInfo.ConvertTime(now, zone).DateTime;
        var at = local.Date.Add(new TimeSpan(hour, minute, 0));
        if (at <= local)
            at = at.AddDays(1);
        return new DateTimeOffset(at, zone.GetUtcOffset(at)) - now;
    }

    internal static bool SaysHitLimit(string reason) =>
        HitLimit().IsMatch(reason) && !WorkerFailures.SaysShortLimit(reason);

    /// <summary>Null for a value too large to be a real wait.</summary>
    private static TimeSpan? Bounded(string value, double secondsPerUnit)
    {
        var seconds = double.Parse(value, CultureInfo.InvariantCulture) * secondsPerUnit;
        return seconds <= TimeSpan.FromDays(30).TotalSeconds ? TimeSpan.FromSeconds(seconds) : null;
    }

    private static FailureClass ClassOf(string? reason, bool timedOut)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return timedOut ? FailureClass.TransientInfra : FailureClass.None;

        // The prefixes the server itself writes come first: what follows them is free text.
        if (LeadExit().Match(reason) is { Success: true } lead)
        {
            // The lead's process failing is never the user's code: unrecognised text is a failure of the infrastructure.
            var said = ClassOf(reason[lead.Length..], timedOut);
            return said is FailureClass.None or FailureClass.UserCodeFailure ? FailureClass.TransientInfra : said;
        }
        // The cap of one job, not a fault of the worker: its circuit stays closed for the other jobs.
        if (Starts(reason, Contracts.FreeLimits.NoRoute))
            return FailureClass.None;
        if (Starts(reason, WorkerFailures.Stuck) || Starts(reason, WorkerFailures.MaxSteps))
            return FailureClass.StuckOrMaxSteps;
        // A worker that went mute is the provider or the CLI hanging, not a loop of the work.
        if (Starts(reason, StuckDetector.SilentPrefix))
            return FailureClass.TransientInfra;
        if (Starts(reason, WorkerFailures.Denied))
        {
            // "worker_denied: <error>" also wraps a provider error the worker surfaced as a refusal: classify what follows.
            var rest = reason[WorkerFailures.Denied.Length..].TrimStart(':', ' ', '\t', '\r', '\n');
            // A refusal the worker wrote itself names the tool and command, which are not a provider error.
            if (Starts(rest, "ACP worker "))
                return FailureClass.PermissionDenied;
            var inner = rest.Length > 0 ? ClassOf(rest, false) : FailureClass.None;
            // A bare word like "unauthorized command" is a refused command, not a bad key: auth needs an HTTP status.
            var providerAuth = inner == FailureClass.ProviderAuthOrBilling && HttpStatus().IsMatch(rest);
            return providerAuth || inner is FailureClass.QuotaExhausted or FailureClass.RateLimited
                or FailureClass.TransientInfra or FailureClass.ContextOverflow
                ? inner
                : FailureClass.PermissionDenied;
        }
        if (Starts(reason, WorkerFailures.NoChangesWarning))
            return FailureClass.NoChanges;
        if (Has(reason, PerRunCap))
            return FailureClass.StuckOrMaxSteps;

        if (Has(reason, Overflow))
            return FailureClass.ContextOverflow;

        var status = HttpStatus().Match(reason) is { Success: true } m ? m.Groups[1].Value : null;
        // A 429 about a per-minute limit clears in seconds: it is not the account's quota, whatever words it uses.
        if (status is "429" && WorkerFailures.SaysShortLimit(reason))
            return FailureClass.RateLimited;
        // Before the auth check: "billing_error" is the account's quota, not a bad key.
        if (Has(reason, Quota) || WorkerFailures.SaysOutOfCredit(reason) || SaysHitLimit(reason)
            || (status is "402" && MoneyWords().IsMatch(reason))
            || (status is "429" && reason.Contains("enforced_spend_limit", StringComparison.OrdinalIgnoreCase)
                && ParseRetryAfter(reason) is null))
            return FailureClass.QuotaExhausted;
        if (status is "429" || reason.Contains("rate limit", StringComparison.OrdinalIgnoreCase) || Has(reason, ShortGate))
            return FailureClass.RateLimited;
        if (status is "401" or "402" or "403" || Has(reason, AuthOrBilling)
            || WorkerFailures.SaysLoginExpired(reason) || ModelNotAvailable().IsMatch(reason))
            return FailureClass.ProviderAuthOrBilling;
        if (status is not null || timedOut || Has(reason, Transient) || ProviderDown.Any(p => Starts(reason, p))
            || Starts(reason, "worker timed out") || Starts(reason, "worker error:") || Starts(reason, "gemini worker error:"))
            return FailureClass.TransientInfra;

        return FailureClass.UserCodeFailure;
    }

    private static bool Starts(string reason, string prefix) => reason.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    private static bool Has(string reason, string[] words) =>
        words.Any(w => reason.Contains(w, StringComparison.OrdinalIgnoreCase));
}
