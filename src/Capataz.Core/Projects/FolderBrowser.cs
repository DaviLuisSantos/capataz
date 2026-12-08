namespace Capataz.Core.Projects;

public sealed record FolderEntry(string Name, string Path, bool IsRepo);

/// <param name="Path">Null at the top level (drives and the user's folder).</param>
/// <param name="Parent">Null at the top level; empty when going up leads to it.</param>
public sealed record FolderListing(string? Path, string? Parent, bool IsRepo, IReadOnlyList<FolderEntry> Entries);

/// <summary>
/// Read-only folder listing behind the web UI's project picker. Only folder names are read; hidden, system and
/// dot or $ folders are left out. A folder counts as a repository when it has a <c>.git</c> entry, without running git.
/// </summary>
public static class FolderBrowser
{
    private const int MaxEntries = 500;
    private const int MaxRepositories = 200;

    private static readonly string[] CommonHomeFolders =
        ["source/repos", "repos", "projects", "dev", "code", "git", "Documents/GitHub"];

    private static readonly EnumerationOptions Options = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
    };

    /// <summary>Subfolders of <paramref name="path"/>; the top level when empty; null when the folder does not exist.</summary>
    public static FolderListing? List(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return TopLevel();
        // A relative path would be resolved against the server's own folder, which means nothing to the user.
        if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path))
            return null;

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return new FolderListing(full, Path.GetDirectoryName(full) ?? "", IsRepository(full), Subfolders(full));
    }

    /// <summary>
    /// Repositories next to the known projects and in the usual places under the user's folder (one level deep),
    /// sorted by name.
    /// </summary>
    public static IReadOnlyList<FolderEntry> FindRepositories(IEnumerable<string> knownProjects, string? home = null)
    {
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = knownProjects
            .Select(p => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(p)))
            .Concat(home.Length == 0 ? [] : CommonHomeFolders.Select(f => Path.GetFullPath(Path.Combine(home, f))))
            .Where(r => !string.IsNullOrEmpty(r) && Directory.Exists(r))
            .Select(r => r!)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        return roots
            .SelectMany(Subfolders)
            .Where(e => e.IsRepo)
            .DistinctBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
            .Take(MaxRepositories)
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static FolderListing TopLevel()
    {
        var entries = new List<FolderEntry>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 0)
            entries.Add(new FolderEntry(home, home, IsRepository(home)));
        entries.AddRange(DriveInfo.GetDrives()
            .Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Network && d.IsReady)
            .Select(d => new FolderEntry(d.Name, d.Name, false)));
        return new FolderListing(null, null, false, entries);
    }

    private static List<FolderEntry> Subfolders(string path)
    {
        try
        {
            return new DirectoryInfo(path).EnumerateDirectories("*", Options)
                .Where(d => d.Name[0] is not ('.' or '$'))
                .Take(MaxEntries)
                .Select(d => new FolderEntry(d.Name, d.FullName, IsRepository(d.FullName)))
                .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // `.git` is a folder in a normal clone and a file in a worktree or submodule.
    private static bool IsRepository(string path) => Path.Exists(Path.Combine(path, ".git"));
}
