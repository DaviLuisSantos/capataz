using System.Text.Json;

namespace Capataz.Core.Config;

/// <summary>A file pattern the repository produces and the role of what matches it.</summary>
public sealed record RepoOutput(string Glob, string? Role = null);

/// <summary>The voice and language of the narration of the repository's deliveries.</summary>
public sealed record RepoNarration(string? Voice = null, string? Language = null);

/// <summary>A command of a repository hook: program and arguments, run without a shell.</summary>
public sealed record RepoHook(string Command, IReadOnlyList<string>? Args = null, int? TimeoutSeconds = null);

/// <summary>The hooks of a repository, by the point of the job where they run.</summary>
public sealed record RepoHooks(
    IReadOnlyList<RepoHook>? PreVerify = null, IReadOnlyList<RepoHook>? PostMerge = null, IReadOnlyList<RepoHook>? OnFailure = null);

/// <summary>A page of the preview to open in the browser, and the size of the window.</summary>
public sealed record VisualCheck(string Path = "/", int Width = 1280, int Height = 800, string? Name = null);

/// <summary>Composition and tracked JSON input shared by Remotion checks and rendering.</summary>
public sealed record RemotionSettings(string? Composition = null, string? PropsFile = null, string? PreviewScene = null);

/// <summary>Where the content of the repository may go; it only adds limits to the ones of the configuration.</summary>
/// <param name="Level">any, no-training or local.</param>
/// <param name="Providers">The only providers (or provider/model) that may receive it; null = all that the level allows.</param>
public sealed record RepoPrivacy(string? Level = null, IReadOnlyList<string>? Providers = null);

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
    IReadOnlyList<string>? LinkDirectories = null,
    RepoHooks? Hooks = null,
    string? PreviewCommand = null,
    string? PreviewUrl = null,
    IReadOnlyList<VisualCheck>? VisualChecks = null,
    TeamOptions? Team = null,
    RemotionSettings? Remotion = null,
    RepoPrivacy? Privacy = null,
    /// <summary>Variables of each worktree, whose values may have <c>{port}</c>, <c>{id}</c> and <c>{cache}</c> of its own.</summary>
    IReadOnlyDictionary<string, string>? Environment = null,
    /// <summary>Run in the worktree before it goes away, to undo what its setup or its tests made outside it.</summary>
    string? TeardownCommand = null,
    /// <summary>By name of what only one subtask at a time may use, the files whose change uses it.</summary>
    IReadOnlyDictionary<string, IReadOnlyList<string>>? ExclusiveResources = null)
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
