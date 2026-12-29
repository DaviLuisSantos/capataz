namespace Capataz.Server;

using Capataz.Core.Api;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using System.Security.Cryptography;
using System.Text.Json;

/// <summary>
/// Commit and push of the user's own checkout: a preview first, and the action only with the token of a preview that is
/// still true.
/// </summary>
public static class LocalGit
{
    private static readonly TimeSpan RemoteCheckTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Something in the repository is in the way; nothing was changed.</summary>
    private sealed class BlockedException(string code, string? detail = null) : InvalidOperationException(code)
    {
        public LocalGitBlocked Blocked { get; } = LocalGitBlocks.Of(code, detail);
    }

    private sealed record GitPreview(string Repo, string Branch, string Head, string Tree, string[] Files, string? Remote, string[] Commits, bool Push, string Index, string? Destination, bool Staged);

    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static async Task<string?> TryGit(string repo, CancellationToken ct, params string[] args)
    {
        try
        {
            return await Git(repo, null, ct, args);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<string> Git(string repo, string? index, CancellationToken ct, params string[] args)
    {
        var env = new Dictionary<string, string> { { "GIT_TERMINAL_PROMPT", "0" } };
        if (index != null) env["GIT_INDEX_FILE"] = index;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var result = await new GitClient().RunAsync(repo, args, env, timeout.Token);

        if (!result.Success)
        {
            throw new InvalidOperationException($"Git command failed: {args.FirstOrDefault() ?? "unknown"}");
        }

        return result.StdOut.TrimEnd((char)13, (char)10);
    }

    private static readonly Dictionary<string, (DateTimeOffset Until, string Digest)> Pending = new();

    private static string Issue(GitPreview snapshot)
    {
        var current = Pending.Values.Where(x => x.Until > DateTimeOffset.Now).ToList();
        if (current.Count >= 128)
        {
            var keysToRemove = Pending.Keys.Take(Pending.Count - 127).ToList();
            foreach (var key in keysToRemove) Pending.Remove(key);
        }

        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(snapshot)));
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        Pending[token] = (DateTimeOffset.Now.AddMinutes(5), digest);
        return token;
    }

    private static void Validate(string token, GitPreview snapshot)
    {
        if (Pending.TryGetValue(token, out var saved))
        {
            if (saved.Until < DateTimeOffset.Now || saved.Digest != Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(snapshot))))
            {
                Pending.Remove(token);
                throw new BlockedException(LocalGitBlocks.Changed);
            }
            Pending.Remove(token);
        }
        else
        {
            throw new BlockedException(LocalGitBlocks.Changed);
        }
    }

    private static async Task<GitPreview> Inspect(string repo, LocalGitIntent intent, CancellationToken ct)
    {
        var push = intent.Push;
        string fullRepo = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo));
        string branch, head, tree; string? remote, destination;
        List<string> files = new();
        List<string> commits = new();

        try
        {
            var toplevel = await TryGit(fullRepo, ct, "rev-parse", "--show-toplevel");
            if (toplevel is null || !string.Equals(Path.GetFullPath(toplevel), fullRepo, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new BlockedException(LocalGitBlocks.NotRepository);

            // Before the branch: a rebase also leaves HEAD detached, and its name says more.
            string gitDir = await Git(fullRepo, null, ct, "rev-parse", "--absolute-git-dir");
            if (OperationIn(gitDir) is { } operation)
                throw new BlockedException(LocalGitBlocks.InProgress, operation);
            if (await Git(fullRepo, null, ct, "ls-files", "--unmerged") != "")
                throw new BlockedException(LocalGitBlocks.Conflict);
            branch = await TryGit(fullRepo, ct, "symbolic-ref", "--short", "HEAD") ?? throw new BlockedException(LocalGitBlocks.Detached);
            head = await TryGit(fullRepo, ct, "rev-parse", "--verify", "-q", "HEAD") ?? throw new BlockedException(LocalGitBlocks.NoCommits);
            var index = await Git(fullRepo, null, ct, "write-tree");

            var headTree = await Git(fullRepo, null, ct, "rev-parse", "HEAD^{tree}");
            string tempPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            if (!intent.Commit)
            {
                // Only the existing commits go: what is loose in the checkout is neither committed nor in the way.
                tree = headTree;
            }
            else if (intent.Staged)
            {
                // The index as it is: what is loose, also in the same files, stays loose.
                tree = index;
                files = Names(await Git(fullRepo, null, ct, "diff", "--cached", "--name-only", "-z", "HEAD"));
            }
            else try
            {
                await Git(fullRepo, tempPath, ct, "read-tree", "HEAD");
                await Git(fullRepo, tempPath, ct, "add", "-A");
                tree = await Git(fullRepo, tempPath, ct, "write-tree");
                files = Names(await Git(fullRepo, tempPath, ct, "diff", "--cached", "--name-only", "-z", "HEAD"));
            }
            finally
            {
                File.Delete(tempPath);
            }

            if (intent.Commit && index != tree && index != headTree)
                throw new BlockedException(LocalGitBlocks.StagedAndLoose);

            remote = null;
            destination = null;
            if (push)
            {
                remote = await TryGit(fullRepo, ct, "rev-parse", "--abbrev-ref", "@{upstream}")
                    ?? throw new BlockedException(LocalGitBlocks.NoUpstream, branch);
                if (remote != "origin/" + branch) throw new BlockedException(LocalGitBlocks.OtherUpstream, remote);
                await CheckRemoteAsync(fullRepo, branch, remote, ct);
                destination = await Git(fullRepo, null, ct, "remote", "get-url", "--push", "--all", "origin");
            }

            var rawCommits = !push ? string.Empty : await Git(fullRepo, null, ct, "log", "--oneline", "@{upstream}..HEAD");
            commits = rawCommits.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();


            if (push && (destination == null || destination.Contains('\n'))) throw new InvalidOperationException();
            return new GitPreview(fullRepo, branch, head, tree, files.ToArray(), remote, commits.ToArray(), push, index, destination, intent.Staged);
        }
        catch (Exception ex) when (ex is not InvalidOperationException and not OperationCanceledException)
        {
            throw new InvalidOperationException("Failed to inspect repository", ex);
        }
    }

    private static List<string> Names(string raw) => [.. raw.Split((char)0, StringSplitOptions.RemoveEmptyEntries)];

    private static string? OperationIn(string gitDir) =>
        File.Exists(Path.Combine(gitDir, "MERGE_HEAD")) ? "merge"
        : File.Exists(Path.Combine(gitDir, "CHERRY_PICK_HEAD")) ? "cherry-pick"
        : File.Exists(Path.Combine(gitDir, "REVERT_HEAD")) ? "revert"
        : Directory.Exists(Path.Combine(gitDir, "rebase-merge")) || Directory.Exists(Path.Combine(gitDir, "rebase-apply")) ? "rebase"
        : null;

    /// <summary>
    /// A push is refused by the remote when it has commits the branch lacks: said before anything is committed. The remote is
    /// asked, because the last fetch may be old; when it does not answer, what is known here decides.
    /// </summary>
    private static async Task CheckRemoteAsync(string repo, string branch, string remote, CancellationToken ct)
    {
        string? there = null;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(RemoteCheckTimeout);
            try
            {
                there = (await TryGit(repo, timeout.Token, "ls-remote", "origin", "refs/heads/" + branch))?.Split('\t')[0];
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }
        if (string.IsNullOrEmpty(there))
            there = await Git(repo, null, ct, "rev-parse", "@{upstream}");
        if (await TryGit(repo, ct, "merge-base", "--is-ancestor", there, "HEAD") is not null)
            return;
        // A commit that was never fetched is unknown here: the last one known tells whether this branch also has its own.
        var known = await TryGit(repo, ct, "cat-file", "-e", there + "^{commit}") is not null ? there : "@{upstream}";
        var own = await Git(repo, null, ct, "rev-list", "--count", known + "..HEAD");
        throw new BlockedException(own == "0" ? LocalGitBlocks.Behind : LocalGitBlocks.Diverged, remote);
    }

    private static async Task<string> Commit(GitPreview s, CancellationToken ct)
    {
        string hash = await Git(s.Repo, null, ct, "commit-tree", s.Tree, "-p", s.Head, "-m", "Commit local via Capataz");
        var refPath = "refs/heads/" + s.Branch;
        if (await Git(s.Repo, null, ct, "symbolic-ref", "HEAD") != refPath || await Git(s.Repo, null, ct, "write-tree") != s.Index)
        {
            throw new BlockedException(LocalGitBlocks.Changed);
        }

        await Git(s.Repo, null, ct, "update-ref", refPath, hash, s.Head);
        if (!s.Staged)
            await Git(s.Repo, null, ct, "read-tree", hash);

        string currentHead = await Git(s.Repo, null, ct, "rev-parse", "HEAD");
        string currentTree = await Git(s.Repo, null, ct, "rev-parse", "HEAD^{tree}");

        if (currentHead != hash || currentTree != s.Tree)
        {
            throw new InvalidOperationException();
        }

        return hash;
    }

    private static async Task<LocalGitResult> Confirm(GitPreview s, string token, CancellationToken ct)
    {
        Validate(token, s);
        string? commit = s.Files.Length > 0 ? await Commit(s, ct) : null;
        bool pushed = false;
        string? partial = null;

        if (s.Push)
        {
            try
            {
                await Push(s, commit ?? s.Head, ct);
                pushed = true;
            }
            catch (Exception ex)
            {
                partial = ex.Message;
            }
        }

        return new LocalGitResult(s.Branch, s.Files, s.Remote, s.Commits, null, commit, pushed, partial, s.Staged);
    }


    private static async Task Push(GitPreview s, string hash, CancellationToken ct)
    {
        var url = await Git(s.Repo, null, ct, new[] { "remote", "get-url", "--push", "--all", "origin" });
        if (url != s.Destination)
            throw new InvalidOperationException("Remote URL mismatch");

        var remoteRef = $"origin/{s.Branch}";
        if (s.Remote != remoteRef)
            throw new InvalidOperationException("Remote reference mismatch");

        var pushArgs = new[] { "push", "--no-force", "--no-follow-tags", $"origin", $"{hash}:refs/heads/{s.Branch}" };
        await Git(s.Repo, null, ct, pushArgs);

        var remoteCheck = await Git(s.Repo, null, ct, new[] { "ls-remote", "origin", $"refs/heads/{s.Branch}" });
        if (!remoteCheck.StartsWith(hash + "\t"))
            throw new InvalidOperationException("Remote push verification failed");
    }

    public static async Task<LocalGitResult> RunAsync(LocalGitRequest request, LocalGitIntent intent, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var s = await Inspect(request.RepoPath, intent, ct);
            string? confirmation = null;

            if (request.Confirmation is null)
            {
                confirmation = s.Files.Length + s.Commits.Length > 0 ? Issue(s) : null;
                return new LocalGitResult(s.Branch, s.Files, s.Remote, s.Commits, confirmation, null, false, null, s.Staged);
            }
            return await Confirm(s, request.Confirmation, ct);
        }
        catch (BlockedException ex)
        {
            return LocalGitResult.Refused(ex.Blocked);
        }
        finally
        {
            Gate.Release();
        }
    }
}
