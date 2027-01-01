using System.Text.Json;
using System.Text.Json.Nodes;
using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <summary>Turns the plan JSON a lead printed into a <see cref="LeadResult"/>.</summary>
public static class LeadPlanParser
{
    /// <summary>Fields of a subtask that are lists, which a model with one item sometimes writes as a text.</summary>
    private static readonly HashSet<string> Lists = new(StringComparer.OrdinalIgnoreCase) { "files", "dependsOn", "contextFiles" };

    /// <param name="blind">The lead had no tools: it named the files without seeing them.</param>
    public static LeadResult FromJson(string json, LeadUsage usage, bool blind = false)
    {
        try
        {
            var plan = Read(json);
            if (plan?.Subtasks is null)
                return new LeadResult(null, "Lead plan has no 'subtasks' array.", usage);
            if (blind)
                plan = plan with { Subtasks = [.. plan.Subtasks.Select(s => s is null ? s! : s with { FilesGuessed = true })] };
            return new LeadResult(plan, null, usage);
        }
        catch (JsonException e)
        {
            return new LeadResult(null, $"Lead plan could not be parsed: {e.Message}", usage);
        }
    }

    /// <summary>The plan as written or, when that cannot be read, without the small faults of a model that writes JSON by hand.</summary>
    private static Plan? Read(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Plan>(json, CapatazJson.Options);
        }
        catch (JsonException)
        {
            if (Repaired(json) is not { } repaired)
                throw;
            return repaired.Deserialize<Plan>(CapatazJson.Options);
        }
    }

    /// <summary>Without comments and trailing commas, and with a single text of <see cref="Lists"/> as a list. Null when it is not JSON.</summary>
    private static JsonNode? Repaired(string json)
    {
        try
        {
            var root = JsonNode.Parse(json,
                documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var subtasks = (root as JsonObject)?.FirstOrDefault(p => p.Key.Equals("subtasks", StringComparison.OrdinalIgnoreCase)).Value;
            foreach (var subtask in (subtasks as JsonArray ?? []).OfType<JsonObject>())
            {
                foreach (var (name, value) in subtask.Where(p => Lists.Contains(p.Key)).ToList())
                {
                    if (value is JsonValue text && text.TryGetValue<string>(out var item))
                        subtask[name] = string.IsNullOrWhiteSpace(item) ? [] : new JsonArray(item);
                }
            }
            return root;
        }
        // ArgumentException: the same property twice.
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }
    }
}
