using System.Collections.Concurrent;
using Capataz.Core.Git;

namespace Capataz.Core.Jobs;

/// <summary>
/// Which files of a repository change together, read from its history: two that nearly always do are one piece of work, and one
/// that changes with everything is where parallel subtasks meet. Who mentions the types of whom was measured on real plans and
/// left out: it marks a third of the pairs of a plan that had no conflict at all.
/// </summary>
public sealed class CouplingMap
{
    private const int MaxCommits = 500;

    /// <summary>A commit with more files than this (a rename, a format) says little about which of them belong together.</summary>
    private const int MaxFilesPerCommit = 20;

    private const int MinTogether = 4;
    private const double MinShare = 0.5;
    private const int MinCentralChanges = 5;
    private const double MinCentralShare = 0.05;
    private const int MinCentralFolders = 10;
    private const int MaxCentral = 10;
    private const int MaxCached = 32;

    // A commit never changes, so its map is built once.
    private static readonly ConcurrentDictionary<(string Repo, string Commit), CouplingMap> Cache = new();

    public static CouplingMap Empty { get; } = new([], null);

    private readonly List<HashSet<string>> _commits;
    private readonly Dictionary<string, int> _changes = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="commits">The files of each commit.</param>
    /// <param name="existing">The files of the base commit, the only ones that can be central; null = all.</param>
    public CouplingMap(IEnumerable<IReadOnlyCollection<string>> commits, IReadOnlySet<string>? existing)
    {
        _commits = [.. commits.Where(c => c.Count is > 1 and <= MaxFilesPerCommit).Select(c => c.ToHashSet(StringComparer.OrdinalIgnoreCase))];
        var folders = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var commit in _commits)
            foreach (var file in commit)
            {
                _changes[file] = _changes.GetValueOrDefault(file) + 1;
                if (!folders.TryGetValue(file, out var near))
                    folders[file] = near = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                near.UnionWith(commit.Where(f => f != file).Select(Folder));
            }
        Central = [.. folders
            .Where(f => f.Value.Count >= MinCentralFolders && _changes[f.Key] >= Math.Max(MinCentralChanges, MinCentralShare * _commits.Count)
                && existing?.Contains(f.Key) != false)
            .OrderByDescending(f => f.Value.Count).ThenBy(f => f.Key, StringComparer.Ordinal)
            .Take(MaxCentral).Select(f => f.Key)];
    }

    /// <summary>The files that change along with files of many folders, the most connected first.</summary>
    public IReadOnlyList<string> Central { get; }

    /// <summary>At least half of the commits that changed one of the files changed the other too, and more than a few times.</summary>
    public bool Coupled(string a, string b)
    {
        if (!_changes.TryGetValue(a, out var ofA) || !_changes.TryGetValue(b, out var ofB) || Math.Min(ofA, ofB) < MinTogether)
            return false;
        var together = _commits.Count(c => c.Contains(a) && c.Contains(b));
        return together >= MinTogether && together >= MinShare * (ofA + ofB - together);
    }

    /// <summary>The map at <paramref name="commit"/>; <see cref="Empty"/> when the history cannot be read.</summary>
    public static async Task<CouplingMap> BuildAsync(GitClient git, string repo, string commit, CancellationToken ct)
    {
        if (Cache.TryGetValue((repo, commit), out var known))
            return known;
        var log = await git.RunAsync(repo,
            ["-c", "core.quotepath=false", "log", $"-{MaxCommits}", "--no-merges", "--name-only", "--format=%x00", commit], ct).ConfigureAwait(false);
        var tree = await git.RunAsync(repo, ["-c", "core.quotepath=false", "ls-tree", "-r", "--name-only", commit], ct).ConfigureAwait(false);
        if (!log.Success || !tree.Success)
            return Empty;
        var map = new CouplingMap(log.StdOut.Split('\0').Select(Lines), Lines(tree.StdOut).ToHashSet(StringComparer.OrdinalIgnoreCase));
        if (Cache.Count >= MaxCached)
            Cache.Clear();
        return Cache[(repo, commit)] = map;
    }

    private static string[] Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Folder(string file) => file.LastIndexOf('/') is >= 0 and var end ? file[..end] : "";
}
