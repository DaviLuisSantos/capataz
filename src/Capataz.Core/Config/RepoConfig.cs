using System.Text.Json;

namespace Capataz.Core.Config;

/// <summary>A file pattern the repository produces and the role of what matches it.</summary>
public sealed record RepoOutput(string Glob, string? Role = null);

/// <summary>The voice and language of the narration of the repository's deliveries.</summary>
public sealed record RepoNarration(string? Voice = null, string? Language = null);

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
    IReadOnlyList<string>? CopyDirectories = null,
    string? Kind = null,
    string? Engine = null,
    IReadOnlyList<RepoOutput>? Outputs = null,
    RepoNarration? Narration = null,
    IReadOnlyList<string>? LinkDirectories = null)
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
