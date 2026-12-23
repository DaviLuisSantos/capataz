using System.Text.Json;
using Capataz.Core.Config;
using Capataz.Core.Git;

namespace Capataz.Core.Projects;

/// <param name="Configured">True when a test command is known (the job will be verified).</param>
/// <param name="CommandSource">Where the commands came from: "config" (.capataz.json), "saved", "detected" or "none".</param>
/// <param name="Refusal">Why a folder without git cannot be used even if the user accepts it; null when it can.</param>
public sealed record ProjectInfo(
    string Path, string Name, bool IsRepo, string? TestCommand, string? BuildCommand, bool Configured, string CommandSource = "none",
    bool AutoMerge = false, string? Refusal = null, string? Kind = null);

public static class CommandSources
{
    public const string Config = "config";
    public const string Saved = "saved";
    public const string Detected = "detected";
    public const string None = "none";
}

public sealed record FolderMemory(string? Last, IReadOnlyList<string> Recent);

/// <summary>A named set of projects in the sidebar. A project belongs to at most one group.</summary>
public sealed record ProjectGroup(string Name, IReadOnlyList<string> Projects);

/// <summary>
/// Remembers what the web UI needs between visits (recent folders, project groups and per-project commands) in
/// <c>ui-state.json</c> under the data directory, so the user's repository is never touched.
/// </summary>
public sealed class ProjectStore(DataPaths paths, WorktreeManager worktrees)
{
    private const int MaxRecent = 10;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string StatePath => Path.Combine(paths.Root, "ui-state.json");

    public async Task<FolderMemory> GetFoldersAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var recent = (await LoadAsync().ConfigureAwait(false)).Recent;
            return new FolderMemory(recent.Count > 0 ? recent[0] : null, recent);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RememberFolderAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = await LoadAsync().ConfigureAwait(false);
            var recent = state.Recent.Where(p => !SamePath(p, path)).Prepend(path).Take(MaxRecent).ToList();
            await SaveAsync(state with { Recent = recent }).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<ProjectGroup>> GetGroupsAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return (await LoadAsync().ConfigureAwait(false)).Groups;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Replaces every group and returns what was kept (see <see cref="CleanGroups"/>).</summary>
    public async Task<IReadOnlyList<ProjectGroup>> SaveGroupsAsync(IEnumerable<ProjectGroup?> groups)
    {
        var clean = CleanGroups(groups);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = await LoadAsync().ConfigureAwait(false);
            await SaveAsync(state with { Groups = clean }).ConfigureAwait(false);
            return clean;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ProjectInfo> GetProjectAsync(string path, CancellationToken ct)
    {
        var root = await worktrees.GetRepositoryRootAsync(path, ct).ConfigureAwait(false);
        if (root is null)
            return new ProjectInfo(path, NameOf(path), false, null, null, false);

        var (test, build, source) = await ResolveCommandsAsync(root, ct).ConfigureAwait(false);
        return new ProjectInfo(root, NameOf(root), true, test, build, !string.IsNullOrWhiteSpace(test), source,
            await GetAutoMergeAsync(root, ct).ConfigureAwait(false), Kind: Clean(SafeLoadRepoConfig(root)?.Kind)?.ToLowerInvariant());
    }

    /// <summary>
    /// Commands for a repository root: <c>.capataz.json</c> (when it has a test or build command), then what was saved
    /// for the project, then <see cref="ProjectDetector"/>. A detection result is saved, so later visits reuse it.
    /// </summary>
    public async Task<(string? Test, string? Build, string Source)> ResolveCommandsAsync(string root, CancellationToken ct)
    {
        var repoConfig = SafeLoadRepoConfig(root);
        if (!string.IsNullOrWhiteSpace(repoConfig?.TestCommand) || !string.IsNullOrWhiteSpace(repoConfig?.BuildCommand))
            return (Clean(repoConfig!.TestCommand), Clean(repoConfig.BuildCommand), CommandSources.Config);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await LoadAsync().ConfigureAwait(false);
            // A saved entry wins even when empty: the user may have said "this project has no tests".
            if (state.Projects.TryGetValue(root, out var saved))
                return (saved.TestCommand, saved.BuildCommand, CommandSources.Saved);

            var detected = ProjectDetector.Detect(root);
            if (detected is null || (detected.TestCommand is null && detected.BuildCommand is null))
                return (null, null, CommandSources.None);

            var projects = new Dictionary<string, SavedCommands>(state.Projects, StringComparer.OrdinalIgnoreCase)
            {
                [root] = new SavedCommands(detected.TestCommand, detected.BuildCommand),
            };
            await SaveAsync(state with { Projects = projects }).ConfigureAwait(false);
            return (detected.TestCommand, detected.BuildCommand, CommandSources.Detected);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveCommandsAsync(string repoRoot, string? testCommand, string? buildCommand)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = await LoadAsync().ConfigureAwait(false);
            var projects = new Dictionary<string, SavedCommands>(state.Projects, StringComparer.OrdinalIgnoreCase)
            {
                [repoRoot] = new SavedCommands(Clean(testCommand), Clean(buildCommand)),
            };
            await SaveAsync(state with { Projects = projects }).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Whether verified and complete work of this project is merged without asking. Off unless turned on.</summary>
    public async Task<bool> GetAutoMergeAsync(string repoRoot, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return (await LoadAsync().ConfigureAwait(false)).AutoMerge.Any(p => SamePath(p, repoRoot));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAutoMergeAsync(string repoRoot, bool enabled)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = await LoadAsync().ConfigureAwait(false);
            var others = state.AutoMerge.Where(p => !SamePath(p, repoRoot));
            await SaveAsync(state with { AutoMerge = (enabled ? others.Append(repoRoot) : others).ToList() }).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static RepoConfig? SafeLoadRepoConfig(string root)
    {
        try
        {
            return RepoConfig.Load(root);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string NameOf(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        var name = Path.GetFileName(trimmed);
        return name.Length > 0 ? name : trimmed;
    }

    // Blank names and paths are dropped, groups with the same name are merged, and a project stays in its first group.
    private static List<ProjectGroup> CleanGroups(IEnumerable<ProjectGroup?> groups)
    {
        var byName = new List<(string Name, List<string> Projects)>();
        var taken = new List<string>();
        foreach (var group in groups)
        {
            if (Clean(group?.Name) is not { } name)
                continue;
            var at = byName.FindIndex(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase));
            if (at < 0)
            {
                at = byName.Count;
                byName.Add((name, []));
            }
            foreach (var path in group!.Projects ?? [])
            {
                if (string.IsNullOrWhiteSpace(path) || taken.Exists(p => SamePath(p, path)))
                    continue;
                taken.Add(path);
                byName[at].Projects.Add(path);
            }
        }
        return byName.Select(g => new ProjectGroup(g.Name, g.Projects)).ToList();
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private async Task<UiState> LoadAsync()
    {
        try
        {
            if (!File.Exists(StatePath))
                return UiState.Empty;
            var json = await File.ReadAllTextAsync(StatePath).ConfigureAwait(false);
            var raw = JsonSerializer.Deserialize<UiState>(json, CapatazJson.Options);
            if (raw is null)
                return UiState.Empty;
            return new UiState(
                (raw.Recent ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Take(MaxRecent).ToList(),
                new Dictionary<string, SavedCommands>(raw.Projects ?? new Dictionary<string, SavedCommands>(), StringComparer.OrdinalIgnoreCase),
                CleanGroups(raw.Groups ?? []),
                raw.AutoMerge ?? []);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return UiState.Empty;
        }
    }

    private async Task SaveAsync(UiState state)
    {
        var json = JsonSerializer.Serialize(state, CapatazJson.Options);
        var temp = StatePath + ".tmp";
        await File.WriteAllTextAsync(temp, json).ConfigureAwait(false);
        File.Move(temp, StatePath, overwrite: true);
    }

    private sealed record SavedCommands(string? TestCommand, string? BuildCommand);

    private sealed record UiState(
        IReadOnlyList<string> Recent, IReadOnlyDictionary<string, SavedCommands> Projects, IReadOnlyList<ProjectGroup> Groups,
        IReadOnlyList<string> AutoMerge)
    {
        public static UiState Empty { get; } =
            new([], new Dictionary<string, SavedCommands>(StringComparer.OrdinalIgnoreCase), [], []);
    }
}
