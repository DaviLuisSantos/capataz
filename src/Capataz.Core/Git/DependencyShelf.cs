using System.Security.Cryptography;
using System.Text;
using Capataz.Core.Config;

namespace Capataz.Core.Git;

/// <summary>
/// Keeps the <c>copyDirectories</c> and <c>linkDirectories</c> folders of removed worktrees for the next ones. Writing thousands of small files is
/// what a new worktree waits for (the antivirus inspects each one), so a folder that is already on disk is renamed into
/// place instead. Each one has a single owner at a time, and whoever takes it must bring it back in line with the source
/// (<see cref="CowCloner.CloneDirectory"/> with <c>mirror</c>): a worker may have changed it.
/// </summary>
public static class DependencyShelf
{
    /// <summary>The folder, beside the worktrees and so on their volume, that holds what is kept.</summary>
    public const string Folder = ".deps";

    /// <summary>Folders kept per source folder: each one is a full copy on disk.</summary>
    public const int MaxPerSource = 8;

    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    // A rename is not a claim: on Windows two simultaneous ones of the same folder can both succeed, the second taking it
    // from where the first put it.
    private static readonly Lock Gate = new();

    public static string For(string worktreePath) =>
        Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktreePath)))!, Folder);

    /// <summary>Moves a kept copy of <paramref name="source"/> to <paramref name="destination"/>. False when there is none.</summary>
    public static bool TryTake(string source, string worktreePath, string destination)
    {
        var shelf = For(worktreePath);
        if (Directory.Exists(destination) || !Directory.Exists(shelf))
            return false;
        lock (Gate)
        {
            foreach (var kept in Directory.GetDirectories(shelf, Key(source) + "-*"))
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    Directory.Move(kept, destination);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Something still holds a file in it.
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Moves the <c>copyDirectories</c> folders of a worktree about to be removed to the shelf. Best effort: what cannot
    /// be kept goes away with the worktree.
    /// </summary>
    public static void Keep(string repoRoot, string worktreePath, WorktreeReaper reaper)
    {
        try
        {
            var shelf = For(worktreePath);
            var config = RepoConfig.Load(repoRoot);
            string[] directories = [.. config?.CopyDirectories ?? [], .. config?.LinkDirectories ?? []];
            if (directories.Length > 0)
            {
                foreach (var (_, source, copy) in WorktreeSetup.ResolveDirectories(repoRoot, worktreePath, directories))
                {
                    // Linked packages are not kept: the next worktree would mirror the source over them.
                    if (!Directory.Exists(source) || !Directory.Exists(copy) || CrossesLink(worktreePath, copy)
                        || DirectoryLinks.ContainsLinks(copy))
                        continue;
                    Directory.CreateDirectory(shelf);
                    // Its age counts from now.
                    Directory.SetLastWriteTimeUtc(copy, DateTime.UtcNow);
                    lock (Gate)
                    {
                        if (Directory.GetDirectories(shelf, Key(source) + "-*").Length < MaxPerSource)
                            Directory.Move(copy, Path.Combine(shelf, $"{Key(source)}-{Guid.NewGuid():N}"));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
        }
        DiscardExpired(Path.GetDirectoryName(For(worktreePath))!, reaper);
    }

    /// <summary>
    /// Discards what nobody took for a week from the shelf of <paramref name="worktreesDirectory"/>. Also called at
    /// startup: a folder whose worktrees are no longer removed would keep its copies forever.
    /// </summary>
    public static void DiscardExpired(string worktreesDirectory, WorktreeReaper reaper)
    {
        var shelf = Path.Combine(worktreesDirectory, Folder);
        try
        {
            if (!Directory.Exists(shelf))
                return;
            lock (Gate)
            {
                foreach (var kept in Directory.GetDirectories(shelf))
                {
                    if (Path.GetFileName(kept) != WorktreeReaper.TrashFolder
                        && DateTime.UtcNow - Directory.GetLastWriteTimeUtc(kept) > MaxAge)
                        reaper.TryDiscard(kept);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// True when <paramref name="copy"/>, or a folder between it and the worktree, is a link: the files would belong to
    /// someone else, and bringing them in line with the source would delete them there.
    /// </summary>
    private static bool CrossesLink(string worktreePath, string copy)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktreePath));
        for (var dir = new DirectoryInfo(copy); dir is not null && dir.FullName.Length > root.Length; dir = dir.Parent)
        {
            if (CowCloner.IsLink(dir))
                return true;
        }
        return false;
    }

    private static string Key(string source)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full));
        return Convert.ToHexStringLower(hash)[..12];
    }
}
