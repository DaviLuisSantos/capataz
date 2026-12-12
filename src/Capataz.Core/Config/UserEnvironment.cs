using System.Text.Json.Nodes;

namespace Capataz.Core.Config;

/// <summary>
/// On Windows a process keeps the environment of whoever started it: an API key saved later (<c>setx</c>, system
/// settings) is not seen by a server started from an older desktop, terminal or server. The keys Capataz reads are
/// taken from the user's saved variables when the process has none.
/// </summary>
public static class UserEnvironment
{
    /// <summary>Imports the API key variables named by the layers (and the fixed ones); returns those that were missing.</summary>
    public static IReadOnlyList<string> ImportApiKeys(JsonObject layers)
    {
        if (!OperatingSystem.IsWindows())
            return [];
        string Named(string section, string fallback) =>
            DetectedLayer.Find(layers, [CapatazOptions.Section, section, "ApiKeyVariable"]) is JsonValue v
            && v.TryGetValue<string>(out var name) && !string.IsNullOrWhiteSpace(name) ? name.Trim() : fallback;
        return Import(
            // The opencode CLI always reads OPENROUTER_API_KEY, whatever the name configured for the client.
            [Named("OpenRouter", new OpenRouterOptions().ApiKeyVariable), new OpenRouterOptions().ApiKeyVariable,
                Named("Gemini", new GeminiOptions().ApiKeyVariable)],
            Environment.GetEnvironmentVariable,
            name => Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User),
            Environment.SetEnvironmentVariable);
    }

    public static IReadOnlyList<string> Import(
        IEnumerable<string> names, Func<string, string?> process, Func<string, string?> user, Action<string, string?> set)
    {
        var imported = new List<string>();
        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(process(name)) || user(name) is not { } value || string.IsNullOrWhiteSpace(value))
                continue;
            set(name, value);
            imported.Add(name);
        }
        return imported;
    }
}
