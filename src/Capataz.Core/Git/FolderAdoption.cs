using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Capataz.Core.Processes;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Git;

public sealed record AdoptedFolder(string Root, string GitDir, string Commit, bool Initialized, int LargeFiles);

/// <summary>
/// Turns a folder without git into a repository whose history lives in the data directory: the folder only gets a
/// one-line <c>.git</c> file. No remote is ever created.
/// </summary>
public sealed class FolderAdoption(GitClient git, WorktreeManager worktrees, DataPaths paths, IOptions<CapatazOptions> options)
{
    private const string Marker = "capataz-folder";
    private const string LargeList = "capataz-large-files";
    private const string Subject = "capataz: estado da pasta";

    /// <summary>Folders that are never part of the state.</summary>
    private static readonly string[] FixedFolders = ["node_modules", ".capataz", OutFolder];

    private const string OutFolder = "out";

    private static readonly string[] ProfileFolderNames =
    [
        "Documents", "Desktop", "Downloads", "Pictures", "Videos", "Music",
        "Documentos", "Área de Trabalho", "Imagens", "Vídeos", "Músicas",
    ];

    private static readonly Environment.SpecialFolder[] ProfileFolders =
    [
        Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyPictures,
        Environment.SpecialFolder.MyVideos, Environment.SpecialFolder.MyMusic,
    ];

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(PathComparer);

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Why <paramref name="folder"/> cannot be adopted; null when it can. Only reads.</summary>
    public static string? Refusal(string folder, PlainFolderOptions options, CancellationToken ct = default)
    {
        var full = Normalize(folder);
        if (!Directory.Exists(full))
            return $"'{full}' does not exist.";
        if (Path.GetPathRoot(full) is { } drive && PathComparer.Equals(Path.TrimEndingDirectorySeparator(drive), full))
            return $"'{full}' is the root of a drive.";

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 0)
        {
            profile = Normalize(profile);
            if (PathComparer.Equals(full, profile))
                return $"'{full}' is the user's profile folder.";
        }
        var standard = ProfileFolders.Select(f => Environment.GetFolderPath(f))
            .Concat(profile.Length > 0 ? ProfileFolderNames.Select(n => Path.Combine(profile, n)) : [])
            .Where(p => p.Length > 0);
        if (standard.Any(p => PathComparer.Equals(full, Normalize(p))))
            return $"'{full}' is a standard folder of the user's profile.";

        return TrackableFiles(full, ct).Take(options.MaxFiles + 1).Count() > options.MaxFiles
            ? $"'{full}' has more than {options.MaxFiles} files (PlainFolders:MaxFiles)."
            : null;
    }

    /// <summary>True when <c>.git</c> is a file pointing to a git directory that carries the marker.</summary>
    public static bool IsAdopted(string root) => AdoptedGitDir(root) is not null;

    /// <summary>The relative paths left out of the last commit of the state for their size.</summary>
    public static IReadOnlyList<string> LargeFiles(string root)
    {
        if (AdoptedGitDir(root) is not { } gitDir)
            return [];
        var list = Path.Combine(gitDir, LargeList);
        return File.Exists(list) ? File.ReadAllLines(list).Where(l => l.Length > 0).ToArray() : [];
    }

    /// <summary>Adopts the folder when it is not adopted yet, then commits its state.</summary>
    public Task<AdoptedFolder> AdoptAsync(string folder, IReadOnlyList<string> outputGlobs, CancellationToken ct) =>
        LockedAsync(folder, async root =>
        {
            var initialized = false;
            var gitDir = AdoptedGitDir(root);
            if (gitDir is null)
            {
                gitDir = await InitializeAsync(root, ct).ConfigureAwait(false);
                initialized = true;
            }
            var (commit, large) = await CommitStateAsync(root, gitDir, outputGlobs, ct).ConfigureAwait(false);
            return new AdoptedFolder(root, gitDir, commit, initialized, large);
        }, ct);

    /// <summary>Commits the state of an adopted folder and returns HEAD.</summary>
    public Task<string> SnapshotAsync(string root, CancellationToken ct) =>
        LockedAsync(root, async folder =>
        {
            var gitDir = AdoptedGitDir(folder)
                ?? throw new InvalidOperationException($"'{folder}' is not an adopted folder.");
            var globs = await File.ReadAllLinesAsync(Path.Combine(gitDir, Marker), ct).ConfigureAwait(false);
            var (commit, _) = await CommitStateAsync(folder, gitDir, globs.Where(g => g.Length > 0).ToArray(), ct).ConfigureAwait(false);
            return commit;
        }, ct);

    private static async Task<T> LockedAsync<T>(string folder, Func<string, Task<T>> action, CancellationToken ct)
    {
        var root = Normalize(folder);
        var gate = Gates.GetOrAdd(root, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await action(root).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException e)
        {
            throw new InvalidOperationException($"No write permission for the folder '{root}': {e.Message}", e);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<string> InitializeAsync(string root, CancellationToken ct)
    {
        var hash = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(root.ToLowerInvariant())))[..12];
        var gitDir = Path.Combine(paths.FoldersDirectory, hash);
        var dotGit = Path.Combine(root, ".git");

        ProbeWrite(root);
        if (File.Exists(dotGit) && GitDirOf(dotGit) is { } target)
        {
            // A link to a git directory that is gone is dropped; one to our own is an adoption that stopped halfway.
            if (!Directory.Exists(target))
                File.Delete(dotGit);
            else if (!PathComparer.Equals(Normalize(target), Normalize(gitDir)))
                throw new InvalidOperationException($"'{root}' already has a git directory.");
        }
        else if (File.Exists(dotGit) || Directory.Exists(dotGit))
        {
            // "init --separate-git-dir" would move an existing repository away.
            throw new InvalidOperationException($"'{root}' already has a git directory.");
        }

        Directory.CreateDirectory(paths.FoldersDirectory);
        await git.RunCheckedAsync(root, ["init", "-q", "--separate-git-dir", gitDir], ct).ConfigureAwait(false);
        await git.RunCheckedAsync(root, ["config", "core.autocrlf", "false"], ct).ConfigureAwait(false);
        // Said outright: a reader that only has the git directory would take its parent for the work tree.
        await git.RunCheckedAsync(root, ["config", "core.worktree", root.Replace('\\', '/')], ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(gitDir, Marker), "", ct).ConfigureAwait(false);
        return gitDir;
    }

    private async Task<(string Commit, int LargeFiles)> CommitStateAsync(
        string root, string gitDir, IReadOnlyList<string> outputGlobs, CancellationToken ct)
    {
        await File.WriteAllLinesAsync(Path.Combine(gitDir, Marker), outputGlobs, ct).ConfigureAwait(false);

        var large = ListLargeFiles(root, outputGlobs);
        await File.WriteAllLinesAsync(Path.Combine(gitDir, LargeList), large, ct).ConfigureAwait(false);

        var exclude = Path.Combine(gitDir, "info", "exclude");
        Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
        // A glob is relative to the folder, so it is anchored there; a pattern without a slash would match at any depth.
        var lines = outputGlobs.Select(g => g.StartsWith('/') || g.StartsWith("**/", StringComparison.Ordinal) ? g : "/" + g)
            .Concat(FixedFolders.Select(f => f + "/"))
            .Concat(large.Select(f => "/" + Escape(f)));
        await File.WriteAllTextAsync(exclude, string.Concat(lines.Select(l => l + "\n")), ct).ConfigureAwait(false);

        var outputs = OutputMatcher(outputGlobs);
        // Only our own patterns: a file tracked in spite of the folder's .gitignore stays tracked.
        var excluded = (await git.RunCheckedAsync(root, ["ls-files", "-z", "-c", "-i", $"--exclude-from={exclude}"], ct)
            .ConfigureAwait(false)).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            // Only the merge of a job that commits its outputs tracks a file there, and the next job starts from it.
            .Where(f => !f.Split('/').SkipLast(1).Contains(OutFolder, PathComparer) || outputs.Match(root, f).HasMatches);
        foreach (var chunk in excluded.Chunk(100))
            await git.RunCheckedAsync(root, ["--literal-pathspecs", "rm", "--cached", "-f", "-q", "--", .. chunk], ct)
                .ConfigureAwait(false);

        if (await worktrees.CommitAllAsync(root, Subject, ct).ConfigureAwait(false) is { } commit)
            return (commit.Commit, large.Count);

        if (await worktrees.ResolveCommitAsync(root, "HEAD", ct).ConfigureAwait(false) is { } head)
            return (head, large.Count);

        // An empty folder still needs a commit for the job to start from.
        var identity = await GitIdentity.ResolveAsync(git, root, ct).ConfigureAwait(false);
        await git.RunCheckedAsync(root,
            [.. identity.Config, "-c", "commit.gpgsign=false", "commit", "--quiet", "--allow-empty", "-m", Subject], ct)
            .ConfigureAwait(false);
        return ((await git.RunCheckedAsync(root, ["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Trim(), large.Count);
    }

    private static Matcher OutputMatcher(IReadOnlyList<string> globs)
    {
        var outputs = new Matcher(StringComparison.OrdinalIgnoreCase);
        foreach (var glob in globs)
            outputs.AddInclude(glob);
        return outputs;
    }

    private IReadOnlyList<string> ListLargeFiles(string root, IReadOnlyList<string> outputGlobs)
    {
        var limit = options.Value.PlainFolders.MaxTrackedFileMb * 1024L * 1024L;
        var outputs = OutputMatcher(outputGlobs);
        return TrackableFiles(root)
            .Where(f => f.Length > limit)
            .Select(f => Path.GetRelativePath(root, f.FullName).Replace('\\', '/'))
            .Where(name => !outputs.Match(root, name).HasMatches)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>The files of the folder outside the fixed folders; links to directories are not followed.</summary>
    private static IEnumerable<FileInfo> TrackableFiles(string root, CancellationToken ct = default)
    {
        var all = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true };
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var entry in directory.EnumerateFileSystemInfos("*", all))
            {
                if (PathComparer.Equals(entry.Name, ".git"))
                    continue;
                if (entry is FileInfo file)
                    yield return file;
                // Cloud placeholders are reparse points too; only a link has a target.
                else if (entry is DirectoryInfo child && !FixedFolders.Contains(child.Name, PathComparer)
                    && !(child.Attributes.HasFlag(FileAttributes.ReparsePoint) && child.LinkTarget is not null))
                    pending.Push(child);
            }
        }
    }

    private static string? AdoptedGitDir(string root)
    {
        var dotGit = Path.Combine(root, ".git");
        if (!File.Exists(dotGit) || GitDirOf(dotGit) is not { } gitDir)
            return null;
        return File.Exists(Path.Combine(gitDir, Marker)) ? gitDir : null;
    }

    /// <summary>The directory a one-line <c>.git</c> file points to; null when the file is something else.</summary>
    private static string? GitDirOf(string dotGit)
    {
        const string prefix = "gitdir:";
        var text = File.ReadAllText(dotGit).Trim();
        if (!text.StartsWith(prefix, StringComparison.Ordinal) || text.Contains('\n'))
            return null;
        var target = text[prefix.Length..].Trim();
        return target.Length == 0 ? null : Path.GetFullPath(target, Path.GetDirectoryName(Path.GetFullPath(dotGit))!);
    }

    private static void ProbeWrite(string root)
    {
        var probe = Path.Combine(root, $".capataz-write-{Guid.NewGuid():N}");
        try
        {
            using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"No write permission for the folder '{root}': {e.Message}", e);
        }
    }

    private static string Normalize(string folder) => Path.TrimEndingDirectorySeparator(RealPath.Resolve(folder));

    /// <summary>A file name as an exclude pattern that matches only itself.</summary>
    private static string Escape(string name)
    {
        var pattern = new StringBuilder();
        var end = name.TrimEnd(' ').Length;
        for (var i = 0; i < name.Length; i++)
        {
            if (name[i] is '\\' or '*' or '?' or '[' || i >= end)
                pattern.Append('\\');
            pattern.Append(name[i]);
        }
        return pattern.ToString();
    }
}
