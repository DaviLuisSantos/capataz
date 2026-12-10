using System.Text.Json;

namespace Capataz.Core.Config;

/// <summary>Per-repository defaults read from <c>.capataz.json</c> at the repo root.</summary>
public sealed record RepoConfig(
    string? TestCommand,
    string? BuildCommand,
    IReadOnlyList<string>? Workers,
    IReadOnlyList<string>? CopyFiles = null,
    string? SetupCommand = null,
    string? BeforeVerifyCommand = null,
    int? SetupTimeoutSeconds = null,
    IReadOnlyList<string>? TestFilePatterns = null,
    string? FixCommand = null,
    IReadOnlyList<string>? CopyDirectories = null)
{
    public const string FileName = ".capataz.json";

    public static RepoConfig? Load(string repoDir)
    {
        var path = Path.Combine(repoDir, FileName);
        if (!File.Exists(path)) return null;
        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<RepoConfig>(json, CapatazJson.Options)
                ?? throw new InvalidDataException($"{FileName}: empty document");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid {FileName} in '{repoDir}': {ex.Message}", ex);
        }
    }
}
