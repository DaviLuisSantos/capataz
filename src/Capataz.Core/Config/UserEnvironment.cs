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
                Named("Gemini", new GeminiOptions().ApiKeyVariable), Named("Anthropic", new AnthropicOptions().ApiKeyVariable), .. CompatibleVariables(layers)],
            Environment.GetEnvironmentVariable,
            name => Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User),
            Environment.SetEnvironmentVariable);
    }

    /// <summary>The key variables of the OpenAiCompatible entries: the presets' and those named in the layers.</summary>
    private static IEnumerable<string> CompatibleVariables(JsonObject layers)
    {
        var names = new CapatazOptions().OpenAiCompatible.ToDictionary(e => e.Key, e => e.Value.ApiKeyVariable, StringComparer.OrdinalIgnoreCase);
        if (DetectedLayer.Find(layers, [CapatazOptions.Section, nameof(CapatazOptions.OpenAiCompatible)]) is JsonObject entries)
        {
            foreach (var (name, entry) in entries)
            {
                if (entry is JsonObject o && o.FirstOrDefault(p => string.Equals(p.Key, "ApiKeyVariable", StringComparison.OrdinalIgnoreCase)).Value is JsonValue v
                    && v.TryGetValue<string>(out var variable))
                    names[name] = variable;
            }
        }
        return names.Values.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim());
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
