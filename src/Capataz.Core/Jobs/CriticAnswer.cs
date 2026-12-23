using System.Text.Json;
using Capataz.Core.Completions;
using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <summary>A null <paramref name="Review"/> means there was no review, and <paramref name="Skipped"/> says why.</summary>
/// <param name="Cut">What the critic read only in part, for its size: the request, the contract or files of the delivery; null when nothing.</param>
/// <param name="Unused">The calls that were paid for and gave no review; null when none.</param>
public sealed record CriticVerdict(CriticReview? Review, string? Provider, string? Model, string? Skipped,
    IReadOnlyList<string>? Cut = null, IReadOnlyList<CriticCall>? Unused = null);

/// <summary>The answer of a critic: its schema and how it is read. Only where a finding points to changes between critics.</summary>
internal static class CriticAnswer
{
    /// <param name="place">What a finding has between its criterion and its message: name and JSON type.</param>
    public static string Schema(params (string Name, string Type)[] place)
    {
        var finding = new Dictionary<string, object>
        {
            ["severity"] = new { type = "string", @enum = new[] { "blocking", "warning", "note" } },
            ["criterion"] = new { type = "string" },
        };
        foreach (var (name, type) in place)
            finding[name] = new { type };
        finding["message"] = new { type = "string" };

        return JsonSerializer.Serialize(new
        {
            type = "object",
            additionalProperties = false,
            properties = new Dictionary<string, object>
            {
                ["approved"] = new { type = "boolean" },
                ["summary"] = new { type = "string" },
                ["findings"] = new
                {
                    type = "array",
                    items = new { type = "object", additionalProperties = false, properties = finding, required = finding.Keys.ToArray() },
                },
            },
            required = new[] { "approved", "summary", "findings" },
        });
    }

    /// <summary>Null when the answer is not JSON or does not say whether it approves.</summary>
    /// <param name="finding">Makes the finding of a severity and a message, taking the rest from its element.</param>
    public static CriticReview? Parse(string json, string provider, TextCompletionResult result,
        Func<JsonElement, string, string, CriticFinding> finding)
    {
        try
        {
            using var doc = JsonDocument.Parse(JsonText.Extract(json));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("approved", out var approved)
                || approved.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return null;
            return new CriticReview(approved.GetBoolean(), Text(root, "summary"), Findings(root, finding), provider,
                result.DurationMs, result.Usage, result.CostUsd);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The findings that say something; an unknown severity is a note.</summary>
    public static List<CriticFinding> Findings(JsonElement root, Func<JsonElement, string, string, CriticFinding> finding)
    {
        var findings = new List<CriticFinding>();
        if (!root.TryGetProperty("findings", out var array) || array.ValueKind != JsonValueKind.Array)
            return findings;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || Text(item, "message") is not { Length: > 0 } message)
                continue;
            var severity = Text(item, "severity").ToLowerInvariant();
            findings.Add(finding(item, severity is "blocking" or "warning" ? severity : "note", message));
        }
        return findings;
    }

    public static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? ""
            : "";
}
