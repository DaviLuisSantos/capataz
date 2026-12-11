using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Capataz.Core.Workers;

/// <summary>
/// Reads quota notices from a line of worker output: the Claude <c>system/api_retry</c> event, the Codex
/// <c>account/rateLimits/updated</c> notification and Codex quota errors. Tolerant of missing fields.
/// </summary>
public static partial class QuotaSignalParser
{
    /// <summary>
    /// Feeds a live quota notice found in <paramref name="line"/> to <paramref name="health"/>, so the circuit opens while
    /// the process still runs. Every path that streams a worker's output calls this; false when the line carries none.
    /// </summary>
    public static bool Report(IWorkerHealth? health, string worker, string? model, string line)
    {
        if (health is null || TryParse(line) is not { } signal)
            return false;
        health.RecordQuotaSignal(worker, signal, model);
        return true;
    }

    public static QuotaFailureSignal? TryParse(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;
        var trimmed = line.TrimStart();
        if (trimmed.Length == 0)
            return null;
        if (trimmed[0] != '{')
            return ParseAgyText(trimmed);

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (Str(root, "type") == "system" && Str(root, "subtype") == "api_retry")
                return ParseClaudeRetry(root);

            if (Str(root, "type") == "rate_limit_event")
                return ParseClaudeRateLimitEvent(root);

            var method = Str(root, "method");
            if (method == "account/rateLimits/updated")
                return ParseRateLimitsUpdated(root);

            if (string.Equals(Str(root, "state"), "ERROR", StringComparison.OrdinalIgnoreCase)
                && ParseAgyText(root.GetRawText()) is { } agy)
                return agy;

            return ParseCodexError(root, method);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"resets?\s+in\s+(?:(\d+)\s*h(?![a-z]))?\s*(?:(\d+)\s*m(?![a-z]))?\s*(?:(\d+)\s*s(?![a-z]))?", RegexOptions.IgnoreCase)]
    private static partial Regex ResetsInPattern();

    /// <summary>Reads "Resets in 114h59m23s" (also "123h", "30m") from a text; null when there is no such duration.</summary>
    public static TimeSpan? ParseResetsIn(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        foreach (Match match in ResetsInPattern().Matches(text))
        {
            if (!match.Groups[1].Success && !match.Groups[2].Success && !match.Groups[3].Success)
                continue;
            var h = match.Groups[1].Success ? double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            var m = match.Groups[2].Success ? double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            var s = match.Groups[3].Success ? double.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
            var span = TimeSpan.FromHours(h) + TimeSpan.FromMinutes(m) + TimeSpan.FromSeconds(s);
            if (span > TimeSpan.Zero)
                return span;
        }
        return null;
    }

    /// <summary>The Antigravity CLI reports an exhausted quota as plain text (<c>AGY_ERROR</c>, "Third-party quota reached").</summary>
    private static QuotaFailureSignal? ParseAgyText(string text)
    {
        var lower = text.ToLowerInvariant();
        var agyMarker = lower.Contains("agy_error", StringComparison.Ordinal);
        var quotaReached = lower.Contains("quota reached", StringComparison.Ordinal)
            && (agyMarker || lower.Contains("third-party", StringComparison.Ordinal) || lower.Contains("resets in", StringComparison.Ordinal));
        if (!quotaReached && !(agyMarker && lower.Contains("quota", StringComparison.Ordinal)))
            return null;

        return new QuotaFailureSignal(FailureClass.QuotaExhausted, "agy: " + Truncate(text), ParseResetsIn(text), null);
    }

    private static QuotaFailureSignal? ParseClaudeRetry(JsonElement root)
    {
        var category = (Str(root, "error") ?? Str(root, "error_type") ?? "").Trim().ToLowerInvariant();
        switch (category)
        {
            case "rate_limit":
            {
                TimeSpan? retry = null;
                if (root.TryGetProperty("retry_delay_ms", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetDouble(out var ms) && ms >= 0)
                    retry = TimeSpan.FromMilliseconds(ms);
                return new QuotaFailureSignal(FailureClass.RateLimited, "claude: rate_limit", retry, null);
            }
            case "billing_error":
            case "account_on_hold":
                return new QuotaFailureSignal(FailureClass.QuotaExhausted, "claude: " + category, null, null);
            default:
                return null;
        }
    }

    private static QuotaFailureSignal? ParseClaudeRateLimitEvent(JsonElement root)
    {
        if (!root.TryGetProperty("rate_limit_info", out var info) || info.ValueKind != JsonValueKind.Object)
            return null;
        if (!string.Equals(Str(info, "status"), "rejected", StringComparison.OrdinalIgnoreCase))
            return null;

        DateTimeOffset? resets = null;
        if (info.TryGetProperty("resetsAt", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt64(out var epoch) && epoch > 0)
            resets = DateTimeOffset.FromUnixTimeSeconds(epoch);

        var limitType = Str(info, "rateLimitType");
        var reason = string.IsNullOrWhiteSpace(limitType)
            ? "claude: rate_limit_event"
            : $"claude: rate_limit_event ({limitType})";
        return new QuotaFailureSignal(FailureClass.QuotaExhausted, reason, null, resets);
    }

    private static QuotaFailureSignal? ParseRateLimitsUpdated(JsonElement root)
    {
        if (!root.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object)
            return null;
        // The payload may nest the windows under "rateLimits".
        var limits = p.TryGetProperty("rateLimits", out var rl) && rl.ValueKind == JsonValueKind.Object ? rl : p;

        DateTimeOffset? resets = null;
        var exhausted = false;
        foreach (var window in new[] { "primary", "secondary" })
        {
            if (!limits.TryGetProperty(window, out var w) || w.ValueKind != JsonValueKind.Object)
                continue;
            if (!w.TryGetProperty("usedPercent", out var up) || up.ValueKind != JsonValueKind.Number || !up.TryGetDouble(out var used) || used < 100)
                continue;
            exhausted = true;
            if (w.TryGetProperty("resetsAt", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt64(out var epoch) && epoch > 0)
            {
                var at = DateTimeOffset.FromUnixTimeSeconds(epoch);
                if (resets is null || at > resets)
                    resets = at;
            }
        }

        return exhausted ? new QuotaFailureSignal(FailureClass.QuotaExhausted, "codex: usage window at 100%", null, resets) : null;
    }

    private static QuotaFailureSignal? ParseCodexError(JsonElement root, string? method)
    {
        var type = Str(root, "type");
        var isError = method == "error" || type is "error" or "turn.failed" or "turn.error";
        JsonElement source = root;
        if (method == "error" && root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object)
            source = p;
        if (!isError && root.TryGetProperty("error", out var top) && top.ValueKind == JsonValueKind.Object && method is null && type is null)
            isError = true; // bare JSON-RPC error reply
        if (!isError)
            return null;

        var text = ErrorText(source);
        if (text.Length == 0)
            return null;
        var lower = text.ToLowerInvariant();

        if (lower.Contains("usage limit", StringComparison.Ordinal) || lower.Contains("usagelimit", StringComparison.Ordinal)
            || lower.Contains("quota", StringComparison.Ordinal) || lower.Contains("insufficient_quota", StringComparison.Ordinal)
            || lower.Contains("hit your limit", StringComparison.Ordinal))
            return new QuotaFailureSignal(FailureClass.QuotaExhausted, "codex: " + Truncate(text), null, null);

        if (lower.Contains("rate limit", StringComparison.Ordinal) || lower.Contains("rate_limit", StringComparison.Ordinal)
            || lower.Contains("ratelimit", StringComparison.Ordinal) || lower.Contains("too many requests", StringComparison.Ordinal)
            || lower.Contains("429", StringComparison.Ordinal))
            return new QuotaFailureSignal(FailureClass.RateLimited, "codex: " + Truncate(text), null, null);

        return null;
    }

    /// <summary>Joins the message and the error codes found in an error object (any of the shapes Codex emits).</summary>
    private static string ErrorText(JsonElement e)
    {
        var parts = new List<string>();
        void Add(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                if (el.GetString() is { Length: > 0 } s) parts.Add(s);
            }
            else if (el.ValueKind == JsonValueKind.Number)
                parts.Add(el.GetRawText());
        }

        foreach (var name in new[] { "message", "code", "codexErrorInfo", "error_type" })
            if (e.TryGetProperty(name, out var v)) Add(v);

        if (e.TryGetProperty("error", out var err))
        {
            if (err.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in new[] { "message", "code", "codexErrorInfo", "type" })
                    if (err.TryGetProperty(name, out var v)) Add(v);
            }
            else Add(err);
        }

        return string.Join(' ', parts);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Truncate(string s) => s.Length <= 200 ? s : s[..200];
}
