using System.Text.Json;
using Capataz.Core.Config;

namespace Capataz.Core.Kinds.Engines;

public static class EngineDetector
{
    /// <summary>
    /// hyperframes or remotion: the <c>engine</c> of the repository configuration, else what <c>package.json</c>
    /// depends on; null when neither says.
    /// </summary>
    public static string? Detect(string? packageJson, RepoConfig? repo)
    {
        if (!string.IsNullOrWhiteSpace(repo?.Engine))
        {
            var engine = repo.Engine.Trim().ToLowerInvariant();
            return engine is HyperFramesEngine.EngineName or RemotionEngine.EngineName ? engine : null;
        }

        if (string.IsNullOrWhiteSpace(packageJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(packageJson);
            if (DependsOn(document.RootElement, HyperFramesEngine.EngineName)) return HyperFramesEngine.EngineName;
            return DependsOn(document.RootElement, RemotionEngine.EngineName) ? RemotionEngine.EngineName : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool DependsOn(JsonElement package, string name) =>
        package.ValueKind == JsonValueKind.Object
        && new[] { "dependencies", "devDependencies" }.Any(section =>
            package.TryGetProperty(section, out var dependencies)
            && dependencies.ValueKind == JsonValueKind.Object
            && dependencies.TryGetProperty(name, out _));
}
