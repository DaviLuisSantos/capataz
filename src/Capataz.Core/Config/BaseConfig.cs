using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Capataz.Core.Config;

/// <summary>Where the base layer came from: the repo file, an override path, or the copy embedded in the build.</summary>
/// <param name="Origin">"repo", "embedded" or "override".</param>
/// <param name="Error">Why the file could not be used (the embedded copy was loaded instead); null when it was fine.</param>
public sealed record BaseConfigSource(string? RepoRoot, string? FilePath, string Origin, string? Error);

/// <summary>
/// The versioned base config (<c>config/base.json</c>): read from the repo the binary was built from, so a
/// <c>git pull</c> updates it without a rebuild; the copy embedded at build time is the fallback.
/// </summary>
public static class BaseConfig
{
    /// <summary>Assembly metadata key holding the repo root recorded at build time.</summary>
    public const string RepoMetadataKey = "CapatazRepoRoot";

    /// <summary>Configuration key (machine layer or environment) of a base file to use instead of the repo's.</summary>
    public const string OverrideKey = "BaseConfigPath";

    /// <summary>Manifest resource name of the embedded copy (in the server assembly).</summary>
    public const string EmbeddedResourceName = "Capataz.base.json";

    internal static readonly JsonDocumentOptions ReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>The override path, else <c>&lt;repo&gt;/config/base.json</c> when it exists, else the embedded copy.</summary>
    public static BaseConfigSource Locate(string? overridePath, string? buildRepoRoot, Func<string, bool> fileExists)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
            return new BaseConfigSource(buildRepoRoot, overridePath, "override", null);
        if (!string.IsNullOrWhiteSpace(buildRepoRoot))
        {
            var file = Path.Combine(buildRepoRoot, "config", "base.json");
            if (fileExists(file))
                return new BaseConfigSource(buildRepoRoot, file, "repo", null);
        }
        return new BaseConfigSource(buildRepoRoot, null, "embedded", null);
    }

    /// <summary>
    /// Reads the located file; an unreadable or invalid one (e.g. a merge conflict) falls back to the embedded copy,
    /// with the reason in <see cref="BaseConfigSource.Error"/>. No embedded copy either gives an empty base.
    /// </summary>
    public static (JsonObject Json, BaseConfigSource Source) Load(BaseConfigSource located, Func<Stream?> embedded)
    {
        string? error = null;
        if (located.FilePath is { } path)
        {
            try
            {
                return (Parse(File.ReadAllText(path)), located);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                error = $"base.json unusable at {path} ({ex.Message}); using the embedded copy";
            }
        }

        var fallback = located with { FilePath = null, Origin = "embedded", Error = error };
        using var stream = embedded();
        if (stream is null)
            return (new JsonObject(), fallback with { Error = error ?? "embedded base.json not found; base layer is empty" });
        using var reader = new StreamReader(stream);
        return (Parse(reader.ReadToEnd()), fallback);
    }

    /// <summary>The repo root recorded in the entry assembly at build time; null when absent (e.g. under a test host).</summary>
    public static string? BuildRepoRoot()
    {
        var value = Assembly.GetEntryAssembly()?
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == RepoMetadataKey)?.Value;
        return string.IsNullOrWhiteSpace(value) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
    }

    internal static JsonObject Parse(string json) =>
        JsonNode.Parse(json, documentOptions: ReadOptions) as JsonObject
        ?? throw new InvalidDataException("the document is not a JSON object");
}
