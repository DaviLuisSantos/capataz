namespace Capataz.Server;

using Capataz.Core.Api;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using System.Security.Cryptography;
using System.Text.Json;

/// <summary>
/// Commit and push of the user's own checkout: a preview first, and the action only with the token of a preview that is
/// still true.
/// </summary>
public static class LocalGit
{
    private static readonly TimeSpan RemoteCheckTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(60);
    private const int MaxHookOutput = 600;

    /// <summary>For all the hooks of a commit together, and for a push with its hook. Below the limit of <see cref="GitClient"/>.</summary>
    public static readonly TimeSpan HookTimeout = TimeSpan.FromSeconds(110);

    /// <summary>Something in the repository is in the way; nothing was changed.</summary>
    private sealed class BlockedException(string code, string? detail = null) : InvalidOperationException(code)
    {
        public LocalGitBlocked Blocked { get; } = LocalGitBlocks.Of(code, detail);
    }

    private sealed record GitPreview(string Repo, string Branch, string Head, string Tree, string[] Files, string? Remote, string[] Commits, bool Push, string Index, string? Destination, bool Staged,
        string? Message, bool Suggested, string[]? Chosen);

    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static Task<string?> TryGit(string repo, CancellationToken ct, params string[] args) => TryGit(repo, null, ct, args);

    private static async Task<string?> TryGit(string repo, string? index, CancellationToken ct, params string[] args)
    {
        try
        {
            return await Git(repo, index, ct, args);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static Task<string> Git(string repo, string? index, CancellationToken ct, params string[] args) =>
        Git(repo, index, GitTimeout, ct, args);

    private static async Task<string> Git(string repo, string? index, TimeSpan limit, CancellationToken ct, params string[] args)
    {
        var env = new Dictionary<string, string> { { "GIT_TERMINAL_PROMPT", "0" } };
        if (index != null) env["GIT_INDEX_FILE"] = index;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        var result = await new GitClient().RunAsync(repo, args, env, timeout.Token);

        if (!result.Success)
        {
            var reason = Tail(result.StdErr);
            throw new InvalidOperationException($"git {args.FirstOrDefault()} failed" + (reason.Length == 0 ? "" : ": " + reason));
        }

        return result.StdOut.TrimEnd((char)13, (char)10);
    }

    /// <summary>The end of what a command printed, where the reason is, without secrets.</summary>
    private static string Tail(string output)
    {
        var text = SecretMask.Apply(output.Trim()) ?? "";
        return text.Length <= MaxHookOutput ? text : "..." + text[^MaxHookOutput..];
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

    private static async Task<GitPreview> Inspect(string repo, string prompt, LocalGitIntent intent, CancellationToken ct)
    {
        var push = intent.Push;
        string fullRepo = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo));
        string branch, head, tree; string? remote, destination;
        List<(char Status, string Path)> changes = new();
        string[]? chosen = null;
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
                changes = await Changes(fullRepo, null, ct);
            }
            else try
            {
                await Git(fullRepo, tempPath, ct, "read-tree", "HEAD");
                await Git(fullRepo, tempPath, ct, "add", "-A");
                tree = await Git(fullRepo, tempPath, ct, "write-tree");
                changes = await Changes(fullRepo, tempPath, ct);
                if (intent.Files is not null)
                {
                    chosen = Choose(intent.Files, changes);
                    await RefuseHalfStaged(fullRepo, chosen, ct);
                    await Git(fullRepo, tempPath, ct, "read-tree", "HEAD");
                    await WithPaths(chosen, list => Git(fullRepo, tempPath, ct, ["--literal-pathspecs", "add", "-A", .. list]));
                    tree = await Git(fullRepo, tempPath, ct, "write-tree");
                    changes = await Changes(fullRepo, tempPath, ct);
                }
            }
            finally
            {
                File.Delete(tempPath);
            }

            if (intent.Commit && chosen is null && index != tree && index != headTree)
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
            var message = changes.Count == 0 ? null : intent.Message ?? LocalGitMessage.Suggest(prompt, changes);
            return new GitPreview(fullRepo, branch, head, tree, [.. changes.Select(c => c.Path)], remote, commits.ToArray(), push, index, destination, intent.Staged,
                message, message is not null && intent.Message is null, chosen);
        }
        catch (Exception ex) when (ex is not InvalidOperationException and not OperationCanceledException)
        {
            throw new InvalidOperationException("Failed to inspect repository", ex);
        }
    }

    /// <summary>What an index changes in HEAD. A rename is its two halves, so that each path can be chosen.</summary>
    private static async Task<List<(char Status, string Path)>> Changes(string repo, string? index, CancellationToken ct)
    {
        var fields = Names(await Git(repo, index, ct, "diff", "--cached", "--no-renames", "--name-status", "-z", "HEAD"));
        return [.. fields.Chunk(2).Select(pair => (pair[0][0], pair[1]))];
    }

    private static string[] Names(string raw) => raw.Split((char)0, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The changed files that the names in the request stand for: a path, or a folder with everything in it.</summary>
    private static string[] Choose(string[] typed, List<(char Status, string Path)> changes)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var chosen = new HashSet<string>(StringComparer.Ordinal);
        var unknown = new List<string>();
        foreach (var name in typed)
        {
            var path = name.Replace('\\', '/').TrimEnd('/');
            if (path.StartsWith("./", StringComparison.Ordinal))
                path = path[2..];
            var found = changes.Where(c => c.Path.Equals(path, comparison) || c.Path.StartsWith(path + "/", comparison)).Select(c => c.Path).ToList();
            if (found.Count == 0)
                unknown.Add(name);
            chosen.UnionWith(found);
        }
        return unknown.Count == 0 ? [.. chosen.Order(StringComparer.Ordinal)] : throw new BlockedException(LocalGitBlocks.UnknownFiles, string.Join(", ", unknown));
    }

    /// <summary>A chosen file whose index differs from both HEAD and the folder: committing the file would lose the staged version.</summary>
    private static async Task RefuseHalfStaged(string repo, string[] chosen, CancellationToken ct)
    {
        var staged = Names(await Git(repo, null, ct, "diff", "--cached", "--no-renames", "--name-only", "-z", "HEAD"));
        var loose = Names(await Git(repo, null, ct, "diff", "--no-renames", "--name-only", "-z"));
        if (chosen.Intersect(staged).Intersect(loose).Any())
            throw new BlockedException(LocalGitBlocks.StagedAndLoose);
    }

    /// <summary>Hands paths to git in a file: many of them do not fit in a command line.</summary>
    private static async Task WithPaths(string[] paths, Func<string[], Task> run)
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, string.Join((char)0, paths));
            await run(["--pathspec-from-file=" + file, "--pathspec-file-nul"]);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>
    /// The hooks a commit in a terminal would run before it is made, over the files of this commit only. One that fails,
    /// takes too long or changes those files stops the commit. Returns the message, which commit-msg may have edited.
    /// </summary>
    private static async Task<string> BeforeCommit(GitPreview s, CancellationToken ct)
    {
        var index = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var message = Path.GetTempFileName();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(HookTimeout);
        try
        {
            await Git(s.Repo, index, ct, "read-tree", s.Tree);
            // The index was made without looking at the folder: refreshed, a hook does not take every file for changed.
            await TryGit(s.Repo, index, ct, "update-index", "-q", "--refresh");
            await File.WriteAllTextAsync(message, s.Message + "\n", ct);

            await Hook("pre-commit");
            await Hook("prepare-commit-msg", message, "message");
            await Hook("commit-msg", message);
            var edited = (await File.ReadAllTextAsync(message, ct)).Trim();
            return edited.Length > 0 ? edited : throw new BlockedException(LocalGitBlocks.HookFailed, "The message was left empty.");
        }
        finally
        {
            File.Delete(message);
            File.Delete(index);
        }

        async Task Hook(string name, params string[] args)
        {
            GitResult result;
            try
            {
                result = await RunHook(s.Repo, index, name, args, limit.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new BlockedException(LocalGitBlocks.HookTimeout, name);
            }
            if (!result.Success)
            {
                // Before 2.36 git has no "hook" command: without a hook to run that is no reason to stop.
                if (result.StdErr.Contains("is not a git command", StringComparison.Ordinal)
                    && !File.Exists(Path.Combine(s.Repo, await Git(s.Repo, null, ct, "rev-parse", "--git-path", "hooks/" + name))))
                    return;
                throw new BlockedException(LocalGitBlocks.HookFailed, $"{name}: {Tail(result.StdErr + "\n" + result.StdOut)}");
            }
            if (await Git(s.Repo, index, ct, "write-tree") != s.Tree)
                throw new BlockedException(LocalGitBlocks.HookChanged, name);
        }
    }

    private static Task<GitResult> RunHook(string repo, string? index, string name, string[] args, CancellationToken ct)
    {
        // No editor can be answered here.
        var env = new Dictionary<string, string> { ["GIT_EDITOR"] = ":" };
        if (index is not null)
            env["GIT_INDEX_FILE"] = index;
        return new GitClient().RunAsync(repo, ["hook", "run", "--ignore-missing", name, "--", .. args], env, ct);
    }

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
        var message = await BeforeCommit(s, ct);
        string hash = await Git(s.Repo, null, ct, "commit-tree", s.Tree, "-p", s.Head, "-m", message);
        var refPath = "refs/heads/" + s.Branch;
        if (await Git(s.Repo, null, ct, "symbolic-ref", "HEAD") != refPath || await Git(s.Repo, null, ct, "write-tree") != s.Index)
        {
            throw new BlockedException(LocalGitBlocks.Changed);
        }

        await Git(s.Repo, null, ct, "update-ref", refPath, hash, s.Head);
        // The chosen files leave the index as committed; what else was staged stays staged.
        if (s.Chosen is { } chosen)
            await WithPaths(chosen, list => Git(s.Repo, null, ct, ["--literal-pathspecs", "reset", "-q", .. list]));
        else if (!s.Staged)
            await Git(s.Repo, null, ct, "read-tree", hash);

        string currentHead = await Git(s.Repo, null, ct, "rev-parse", "HEAD");
        string currentTree = await Git(s.Repo, null, ct, "rev-parse", "HEAD^{tree}");

        if (currentHead != hash || currentTree != s.Tree)
        {
            throw new InvalidOperationException();
        }

        // As in git, the commit is made whatever this one says.
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(GitTimeout);
            await RunHook(s.Repo, null, "post-commit", [], limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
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
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                partial = "git push did not finish in time";
            }
            catch (Exception ex)
            {
                partial = ex.Message;
            }
        }

        return new LocalGitResult(s.Branch, s.Files, s.Remote, s.Commits, null, commit, pushed, partial, s.Staged,
            Message: s.Message, Suggested: s.Suggested, Chosen: s.Chosen is not null);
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
        await Git(s.Repo, null, HookTimeout, ct, pushArgs);

        var remoteCheck = await Git(s.Repo, null, ct, new[] { "ls-remote", "origin", $"refs/heads/{s.Branch}" });
        if (!remoteCheck.StartsWith(hash + "\t"))
            throw new InvalidOperationException("Remote push verification failed");
    }

    public static async Task<LocalGitResult> RunAsync(LocalGitRequest request, LocalGitIntent intent, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var s = await Inspect(request.RepoPath, request.Prompt, intent, ct);
            string? confirmation = null;

            if (request.Confirmation is null)
            {
                confirmation = s.Files.Length + s.Commits.Length > 0 ? Issue(s) : null;
                return new LocalGitResult(s.Branch, s.Files, s.Remote, s.Commits, confirmation, null, false, null, s.Staged,
                    Message: s.Message, Suggested: s.Suggested, Chosen: s.Chosen is not null);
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
