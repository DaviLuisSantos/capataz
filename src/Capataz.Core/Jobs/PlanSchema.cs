using System.Text.Json;
using System.Text.Json.Nodes;

namespace Capataz.Core.Jobs;

/// <summary>JSON Schema the lead must answer with.</summary>
public static class PlanSchema
{
    /// <summary>Schema with the worker field left as a free string.</summary>
    public static string Json { get; } = Build(null);

    /// <summary>Schema whose <c>worker</c> is an enum of the allowed workers (cheapest first).</summary>
    public static string For(IReadOnlyCollection<string> allowedWorkers) => Build(allowedWorkers);

    /// <summary>Like <see cref="For"/>, but every property is required (OpenAI strict schemas demand it).</summary>
    public static string ForStrict(IReadOnlyCollection<string> allowedWorkers) => Build(allowedWorkers, strict: true);

    private static string Build(IReadOnlyCollection<string>? workers, bool strict = false)
    {
        static JsonObject Str() => new() { ["type"] = "string" };
        static JsonObject StrList() => new() { ["type"] = "array", ["items"] = Str() };

        var worker = Str();
        if (workers is { Count: > 0 })
            worker["enum"] = new JsonArray(workers.Select(w => (JsonNode)JsonValue.Create(w)!).ToArray());

        var subtask = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["id"] = Str(),
                ["title"] = Str(),
                ["description"] = Str(),
                ["files"] = StrList(),
                ["dependsOn"] = StrList(),
                ["acceptance"] = Str(),
                ["worker"] = worker,
                ["verifyAlone"] = new JsonObject { ["type"] = "boolean" },
                ["decisions"] = StrList(),
            },
            ["required"] = new JsonArray("id", "title", "description", "files", "dependsOn", "acceptance", "worker", "verifyAlone", "decisions"),
            ["additionalProperties"] = false,
        };

        var root = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["summary"] = Str(),
                ["atomic"] = new JsonObject { ["type"] = "boolean" },
                ["subtasks"] = new JsonObject { ["type"] = "array", ["minItems"] = 1, ["items"] = subtask },
            },
            ["required"] = strict ? new JsonArray("summary", "atomic", "subtasks") : new JsonArray("atomic", "subtasks"),
            ["additionalProperties"] = false,
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }
}
