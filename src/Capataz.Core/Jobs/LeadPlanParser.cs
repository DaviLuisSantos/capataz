using System.Text.Json;
using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <summary>Turns the plan JSON a lead printed into a <see cref="LeadResult"/>.</summary>
public static class LeadPlanParser
{
    public static LeadResult FromJson(string json, LeadUsage usage)
    {
        try
        {
            var plan = JsonSerializer.Deserialize<Plan>(json, CapatazJson.Options);
            if (plan?.Subtasks is null)
                return new LeadResult(null, "Lead plan has no 'subtasks' array.", usage);
            return new LeadResult(plan, null, usage);
        }
        catch (JsonException e)
        {
            return new LeadResult(null, $"Lead plan could not be parsed: {e.Message}", usage);
        }
    }

    internal static string StripFences(string text)
    {
        var t = text.Trim();
        if (!t.StartsWith("```", StringComparison.Ordinal)) return t;
        var nl = t.IndexOf('\n');
        if (nl < 0) return t;
        t = t[(nl + 1)..];
        var end = t.LastIndexOf("```", StringComparison.Ordinal);
        if (end >= 0) t = t[..end];
        return t.Trim();
    }
}
