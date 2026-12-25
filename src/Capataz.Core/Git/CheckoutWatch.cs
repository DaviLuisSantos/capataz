namespace Capataz.Core.Git;

/// <summary>A file with uncommitted changes: git's status code, and its size and write time (-1 and default when gone).</summary>
public sealed record CheckoutFile(string Code, long Length, DateTime WrittenUtc);

/// <summary>The files of a checkout with uncommitted changes, by path relative to the repository.</summary>
public sealed record CheckoutSnapshot(IReadOnlyDictionary<string, CheckoutFile> Files);

/// <summary>
/// Compares the user's checkout before and after a worker runs, to tell that it changed meanwhile. Only the files with
/// uncommitted changes are compared, so a merge or a commit of the user says nothing. Reading only.
/// </summary>
public static class CheckoutWatch
{
    private const int MaxDirtyFiles = 2000;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly GitClient Git = new();

    /// <summary>Null when git fails or takes too long, the folder is no repository or has too many dirty files.</summary>
    public static async Task<CheckoutSnapshot?> TakeAsync(string repo, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var limit = new CancellationTokenSource(Limit);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            // No optional locks: reading must not rewrite the user's index.
            var status = await Git.RunAsync(
                repo,
                ["--no-optional-locks", "-c", "core.quotepath=false", "status", "--porcelain", "-z", "--untracked-files=all"],
                linked.Token).ConfigureAwait(false);
            if (!status.Success)
                return null;

            var files = new Dictionary<string, CheckoutFile>(StringComparer.Ordinal);
            var entries = status.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < entries.Length; i++)
            {
                if (entries[i].Length < 4)
                    continue;
                var code = entries[i][..2];
                var path = entries[i][3..];
                // The path a rename or a copy came from is an entry of its own.
                if (code.Contains('R') || code.Contains('C'))
                    i++;
                // A folder is listed only when it is a repository of its own, such as a worktree of Capataz inside this one.
                if (path.EndsWith('/'))
                    continue;
                if (files.Count == MaxDirtyFiles)
                    return null;
                var file = new FileInfo(Path.Combine(repo, path));
                files[path] = file.Exists
                    ? new CheckoutFile(code, file.Length, file.LastWriteTimeUtc)
                    : new CheckoutFile(code, -1, default);
            }
            return new CheckoutSnapshot(files);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>The files that became dirty, or were and changed in size, date or code. One that became clean does not count.</summary>
    public static IReadOnlyList<string> Changed(CheckoutSnapshot before, CheckoutSnapshot after) =>
    [
        .. after.Files
            .Where(f => !before.Files.TryGetValue(f.Key, out var was) || was != f.Value)
            .Select(f => f.Key)
            .Order(StringComparer.Ordinal),
    ];
}
