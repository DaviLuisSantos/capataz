using System.Text.Json;
using System.Text.Json.Nodes;

namespace Capataz.Core.Jobs;

/// <summary>JSON Schema the lead must answer with.</summary>
/// <remarks>
/// The schema a lead must follow (<see cref="For"/>) caps sizes so that a runaway answer cannot produce a huge plan. The
/// caps are well above the largest real plans (14 subtasks, descriptions of 4.3k characters, 25 files in a subtask). The
/// strict schema (<see cref="ForStrict"/>, Codex and dsh) has none: OpenAI strict schemas do not accept every keyword,
/// and those leads' plans are not limited by size, the same as the validator.
/// </remarks>
public static class PlanSchema
{
    /// <summary>Changes whenever the schema or its meaning changes; part of the key of a reused plan.</summary>
    public const int Version = 5;

    public const int MaxSubtasks = 24;
    public const int MaxDescriptionChars = 8000;
    public const int MaxSummaryChars = 4000;
    public const int MaxAcceptanceChars = 3000;
    public const int MaxTitleChars = 300;
    public const int MaxIdChars = 64;
    public const int MaxFiles = 200;
    public const int MaxPathChars = 400;
    public const int MaxDependsOn = 30;
    public const int MaxDecisions = 30;
    public const int MaxDecisionChars = 1500;
    public const int MaxContextFiles = 12;

    /// <summary>Schema with the worker field left as a free string.</summary>
    public static string Json { get; } = Build(null);

    /// <summary>Schema whose <c>worker</c> is an enum of the allowed workers (cheapest first).</summary>
    public static string For(IReadOnlyCollection<string> allowedWorkers) => Build(allowedWorkers);

    /// <summary>Like <see cref="For"/>, but every property is required (OpenAI strict schemas demand it).</summary>
    public static string ForStrict(IReadOnlyCollection<string> allowedWorkers) => Build(allowedWorkers, strict: true);

    private static string Build(IReadOnlyCollection<string>? workers, bool strict = false)
    {
        // The strict schema stays without size keywords.
        var limits = !strict;
        JsonObject Str(int maxLength = 0)
        {
            var s = new JsonObject { ["type"] = "string" };
            if (limits && maxLength > 0) s["maxLength"] = maxLength;
            return s;
        }
        JsonObject StrList(int maxItems, int maxLength = 0)
        {
            var a = new JsonObject { ["type"] = "array", ["items"] = Str(maxLength) };
            if (limits) a["maxItems"] = maxItems;
            return a;
        }

        var worker = Str();
        if (workers is { Count: > 0 })
            worker["enum"] = new JsonArray(workers.Select(w => (JsonNode)JsonValue.Create(w)!).ToArray());

        var subtask = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["id"] = Str(MaxIdChars),
                ["title"] = Str(MaxTitleChars),
                ["description"] = Str(MaxDescriptionChars),
                ["files"] = StrList(MaxFiles, MaxPathChars),
                ["dependsOn"] = StrList(MaxDependsOn, MaxIdChars),
                ["acceptance"] = Str(MaxAcceptanceChars),
                ["worker"] = worker,
                ["verifyAlone"] = new JsonObject { ["type"] = "boolean" },
                ["decisions"] = StrList(MaxDecisions, MaxDecisionChars),
                ["contextFiles"] = StrList(MaxContextFiles, MaxPathChars),
            },
            ["required"] = new JsonArray("id", "title", "description", "files", "dependsOn", "acceptance", "worker", "verifyAlone", "decisions", "contextFiles"),
            ["additionalProperties"] = false,
        };

        // New nullable fields keep old lead responses valid; strict providers require every key.
        var properties = (JsonObject)subtask["properties"]!;
        foreach (var field in new[] { "model", "effort", "rolePrompt", "assignee", "kind", "objective", "verify" })
        {
            properties[field] = new JsonObject { ["type"] = new JsonArray("string", "null") };
            if (strict) ((JsonArray)subtask["required"]!).Add(field);
        }
        properties["inScope"] = new JsonObject
        {
            ["type"] = new JsonArray("array", "null"), ["items"] = Str(MaxPathChars),
        };
        if (strict) ((JsonArray)subtask["required"]!).Add("inScope");

        var subtasks = new JsonObject { ["type"] = "array", ["minItems"] = 1, ["items"] = subtask };
        if (limits) subtasks["maxItems"] = MaxSubtasks;
        var root = new JsonObject
        {
            ["type"] = "object",
            // "atomic" comes first: a plan read while it is written needs it before the first subtask.
            ["properties"] = new JsonObject
            {
                ["atomic"] = new JsonObject { ["type"] = "boolean" },
                ["summary"] = Str(MaxSummaryChars),
                ["subtasks"] = subtasks,
            },
            ["required"] = strict ? new JsonArray("atomic", "summary", "subtasks") : new JsonArray("atomic", "subtasks"),
            ["additionalProperties"] = false,
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }
}
