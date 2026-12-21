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
}
