using Capataz.Core.Config;

namespace Capataz.Core.Jobs;

/// <summary>
/// What only one subtask at a time may write, although each one names a file of its own: two migrations of the same folder, a
/// package manifest and the lockfile it changes, the output of one generator. Each passes alone and they break together.
/// A repository names others in the <c>exclusiveResources</c> of its <c>.capataz.json</c>.
/// </summary>
public static class ExclusiveResources
{
    private static readonly string[] Folders = ["migrations", "generated", "__generated__"];

    // Manifest and lockfiles of each package manager, in lower case.
    private static readonly (string Manifest, string[] Locks)[] Packages =
    [
        ("package.json", ["package-lock.json", "npm-shrinkwrap.json", "yarn.lock", "pnpm-lock.yaml", "bun.lock", "bun.lockb"]),
        ("cargo.toml", ["cargo.lock"]),
        ("go.mod", ["go.sum"]),
        ("pyproject.toml", ["poetry.lock", "uv.lock", "pdm.lock"]),
        ("pipfile", ["pipfile.lock"]),
        ("gemfile", ["gemfile.lock"]),
        ("composer.json", ["composer.lock"]),
    ];

    /// <summary>The first pair of files, one of each list, that are the same file or write the same resource; null when there is none.</summary>
    /// <param name="named">Those the repository names (<see cref="Of"/>).</param>
    public static (string Before, string After)? Shared(
        IReadOnlyList<string>? before, IReadOnlyList<string>? after, IReadOnlyDictionary<string, IReadOnlyList<string>>? named = null)
    {
        var (a, b) = (PlanValidator.Normalize(before ?? []).ToList(), PlanValidator.Normalize(after ?? []).ToList());
        var pairs = a.SelectMany(x => b, (x, y) => (Before: x, After: y)).ToList();
        foreach (var same in new Func<string, string, bool>[] { PlanValidator.Overlaps, SameResource, SameNamed })
            foreach (var pair in pairs)
                if (same(pair.Before, pair.After))
                    return pair;
        return null;

        bool SameNamed(string x, string y) => named?.Values.Any(globs => ContractPlan.Matches(x, globs) && ContractPlan.Matches(y, globs)) == true;
    }

    /// <summary>The names of what these files use, among the ones the repository names.</summary>
    public static IReadOnlyList<string> Used(IReadOnlyList<string>? files, IReadOnlyDictionary<string, IReadOnlyList<string>>? named) =>
        named is null || files is null ? [] : [.. named.Where(n => files.Any(f => ContractPlan.Matches(f, n.Value ?? []))).Select(n => n.Key)];

    /// <summary>What the repository names; null when it names nothing or its file cannot be read, which who uses it for more reports.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>>? Of(string repoPath)
    {
        try
        {
            return RepoConfig.Load(repoPath)?.ExclusiveResources is { Count: > 0 } named
                ? named.Where(n => n.Value is { Count: > 0 }).ToDictionary(n => n.Key, n => n.Value) : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool SameResource(string a, string b) =>
        (Folder(a) is { } folder && folder == Folder(b)) || Locks(a, b) || Locks(b, a);

    /// <summary>The path up to the migrations or generated folder: those of another project are another resource.</summary>
    private static string? Folder(string path)
    {
        var parts = path.Split('/');
        // The last part is the file, or empty for a folder.
        var at = Array.FindIndex(parts, 0, parts.Length - 1, p => Folders.Contains(p));
        return at < 0 ? null : string.Join('/', parts[..(at + 1)]);
    }

    /// <summary>A lockfile also covers the packages in the folders below it (workspaces).</summary>
    private static bool Locks(string lockFile, string manifest)
    {
        var (folder, name) = Split(lockFile);
        var (below, other) = Split(manifest);
        return below.StartsWith(folder, StringComparison.Ordinal)
            && Packages.Any(p => p.Manifest == other && p.Locks.Contains(name));
    }

    private static (string Folder, string Name) Split(string path)
    {
        var slash = path.LastIndexOf('/') + 1;
        return (path[..slash], path[slash..]);
    }
}
