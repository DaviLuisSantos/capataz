using System.Collections.Concurrent;
using Capataz.Core.Processes;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Git;

/// <summary>Exclusive use of a shared worktree; disposing it only frees the worktree for the next holder.</summary>
public sealed class SharedWorktreeLease : IAsyncDisposable
{
    private SemaphoreSlim? _gate;

    internal SharedWorktreeLease(string path, SemaphoreSlim gate)
    {
        Path = path;
        _gate = gate;
    }

    public string Path { get; }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _gate, null)?.Release();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// One reusable detached worktree per repository for read-only runs, so a question does not pay for a new checkout.
/// It has a single holder at a time and is reset to the requested commit when acquired.
/// </summary>
public sealed class SharedWorktreePool(
    GitClient git,
    WorktreeManager worktrees,
    DataPaths paths,
    IOptions<CapatazOptions>? options = null)
{
    // Keyed by the worktree path, which derives from the normalized repository path.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    /// <summary>
    /// Returns the repository's worktree checked out at <paramref name="commit"/>, or null, without waiting, when it is
    /// in use (or reuse is turned off).
    /// </summary>
    public async Task<SharedWorktreeLease?> TryAcquireAsync(string repo, string commit, CancellationToken ct = default)
    {
        if (options?.Value.ReuseQuestionWorktree == false)
            return null;

        var path = paths.QuestionWorktree(repo);
        var gate = _gates.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false))
            return null;
        try
        {
            await PrepareAsync(repo, path, commit, ct).ConfigureAwait(false);
            return new SharedWorktreeLease(path, gate);
        }
        catch
        {
            gate.Release();
            throw;
        }
    }

    private async Task PrepareAsync(string repo, string path, string commit, CancellationToken ct)
    {
        if (await IsWorktreeOfAsync(repo, path, ct).ConfigureAwait(false))
        {
            try
            {
                await git.RunCheckedAsync(path, ["checkout", "--quiet", "--detach", "--force", commit], ct).ConfigureAwait(false);
                await git.RunCheckedAsync(path, ["clean", "--quiet", "-fdx"], ct).ConfigureAwait(false);
                return;
            }
            catch (GitException)
            {
                // E.g. an index.lock left by a killed git: start over with a new worktree.
            }
        }

        // An interrupted "worktree add" leaves the registration locked, which prune would skip.
        await git.RunAsync(repo, ["worktree", "unlock", path], ct).ConfigureAwait(false);
        await worktrees.RemoveWorktreeAsync(repo, path, ct).ConfigureAwait(false);
        await worktrees.CreateDetachedWorktreeAsync(repo, path, commit, ct).ConfigureAwait(false);
    }

    private async Task<bool> IsWorktreeOfAsync(string repo, string path, CancellationToken ct)
    {
        // Without its ".git" file git would answer for an enclosing repository, which the reset must never touch.
        if (!File.Exists(Path.Combine(path, ".git")))
            return false;

        string[] query = ["rev-parse", "--show-toplevel", "--git-common-dir"];
        var own = await git.RunAsync(path, query, ct).ConfigureAwait(false);
        if (!own.Success)
            return false;
        var expected = await git.RunAsync(repo, query, ct).ConfigureAwait(false);
        if (!expected.Success)
            return false;

        var ownLines = Lines(own.StdOut);
        var expectedLines = Lines(expected.StdOut);
        return ownLines.Length == 2 && expectedLines.Length == 2
            && SamePath(ownLines[0], path)
            && SamePath(Path.GetFullPath(ownLines[1], path), Path.GetFullPath(expectedLines[1], repo));
    }

    private static string[] Lines(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool SamePath(string a, string b) => string.Equals(
        RealPath.Resolve(a), RealPath.Resolve(b),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
