using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Capataz.Core.Workers;

public sealed class FailureCategoryJsonConverter()
    : JsonStringEnumConverter<FailureCategory>(JsonNamingPolicy.SnakeCaseLower);

[JsonConverter(typeof(FailureCategoryJsonConverter))]
public enum FailureCategory
{
    Other,
    Quota,
    Credits,
    Permission,
    Loop,
    NoChanges,
    Timeout,
    Infra,
    PlanRejected,
    /// <summary>The provider refused the call for lack of a valid login.</summary>
    Auth,
}

/// <summary>
/// Classifies a failure reason into a stable category for grouping and analytics.
/// Pure function: same input always produces same output.
/// </summary>
public static partial class FailureCategoryClassifier
{
    private static readonly string[] QuotaPatterns =
    [
        "hit your 5-hour limit",
        "hit your limit",
        "quota cooldown",
        "quota reached",
        "quota exceeded",
        "daily free quota exhausted",
        "daily free limit reached",
        "free quota blocked",
        "free-models-per-day",
        "free usage limit reached",
        "rate limit exceeded: free",
        "weekly rate limit",
        "100% used",
        "enforced_spend_limit_reached",
        "spend limit",
        "billing_error",
        "account_on_hold",
        "insufficient balance",
        "sem saldo",
    ];

    private static readonly string[] CreditsPatterns =
    [
        "credits are depleted",
        "prepayment credits",
        "your prepay",
        "credit balance is too low",
        "insufficient credits",
        "billing hard limit",
        WorkerFailures.OutOfCredit,
    ];

    private static readonly string[] PermissionPatterns =
    [
        "worker_denied: acp worker requested permission outside worktree",
        "worker_denied: acp worker requested permission",
        "unsafe command",
        "permission denied",
        "unauthorized command",
        "refused to run",
        "command not allowed",
    ];

    private static readonly string[] LoopPatterns =
    [
        "stuck_loop",
        "stuck loop",
        "repeated tool",
        "max_steps",
        "step limit reached",
    ];

    private static readonly string[] NoChangesPatterns =
    [
        "worker finished without changing any file",
        "no files changed",
        "no_changes",
        "no changes made",
    ];

    private static readonly string[] TimeoutPatterns =
    [
        "worker timed out after",
        "timed out after",
        "process tree killed",
        "timeout",
    ];

    private static readonly string[] InfraPatterns =
    [
        "interrupted (server shutting down)",
        "server shutting down",
        "service unavailable",
        "overloaded",
        "connection refused",
        "econnrefused",
        "provider down",
        "gemini timed out",
        "gemini failed:",
        "gemini api timed out",
        "openrouter timed out",
        "openrouter failed",
        "lead timed out",
        "lead failed:",
    ];

    [GeneratedRegex(@"\b(?:HTTP/?[\d.]*\s+|status[:=\s]+|QUOTA\s*\(|code[:=\s]+)(402|429)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HttpStatusCreditsOrQuota();

    /// <summary>
    /// Classifies a failure reason string into a FailureCategory.
    /// </summary>
    public static FailureCategory Classify(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return FailureCategory.Other;

        if (WorkerFailures.SaysLoginExpired(reason))
            return FailureCategory.Auth;

        var lower = reason.ToLowerInvariant();

        // Check for credits first (more specific than quota)
        if (CreditsPatterns.Any(p => lower.Contains(p, StringComparison.OrdinalIgnoreCase)))
            return FailureCategory.Credits;

        // HTTP 402/429 with credit depletion language -> credits
        var httpMatch = HttpStatusCreditsOrQuota().Match(reason);
        if (httpMatch.Success)
        {
            var status = httpMatch.Groups[1].Value;
            if (status == "402" || (status == "429" && (lower.Contains("credit") || lower.Contains("prepay") || lower.Contains("deplet"))))
                return FailureCategory.Credits;
        }

        // Quota patterns
        if (QuotaPatterns.Any(p => lower.Contains(p, StringComparison.OrdinalIgnoreCase))
            || FailureClassifier.SaysHitLimit(reason))
            return FailureCategory.Quota;

        // HTTP 429 without credit language -> quota
        if (httpMatch.Success && httpMatch.Groups[1].Value == "429")
            return FailureCategory.Quota;

        // Permission patterns (check before loop because worker_denied can wrap other things)
        if (PermissionPatterns.Any(p => lower.Contains(p, StringComparison.OrdinalIgnoreCase)))
            return FailureCategory.Permission;

        // Timeout patterns (check before loop so "worker timed out" wins over "max_steps")
        if (TimeoutPatterns.Any(p => lower.Contains(p, StringComparison.OrdinalIgnoreCase)))
            return FailureCategory.Timeout;

        // Loop patterns
        if (LoopPatterns.Any(p => lower.Contains(p, StringComparison.OrdinalIgnoreCase)))
            return FailureCategory.Loop;

        // No changes patterns
        if (NoChangesPatterns.Any(p => lower.Contains(p, StringComparison.OrdinalIgnoreCase)))
            return FailureCategory.NoChanges;

        // Infra patterns
        if (InfraPatterns.Any(p => lower.Contains(p, StringComparison.OrdinalIgnoreCase)))
            return FailureCategory.Infra;

        // "plan rejected" (case insensitive) only when no other category matched
        if (lower.Contains("plan rejected"))
            return FailureCategory.PlanRejected;

        return FailureCategory.Other;
    }
}
