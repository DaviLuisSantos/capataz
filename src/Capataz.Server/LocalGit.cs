namespace Capataz.Server;

using Capataz.Core.Git;
using Capataz.Core.Jobs;
using System.Security.Cryptography;
using System.Text.Json;

public sealed record LocalGitRequest(string RepoPath, string Prompt, string? Confirmation = null);

public sealed record LocalGitResult(string Branch, string[] Files, string? Remote, string[] Commits, string? Confirmation, string? Commit, bool Pushed, string? Partial);

public static partial class LocalGit
{
    private sealed record GitPreview(string Repo, string Branch, string Head, string Tree, string[] Files, string? Remote, string[] Commits, bool Push, string Index, string? Destination);

    private static readonly SemaphoreSlim Gate = new(1, 1);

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
                throw new InvalidOperationException("Token expirado ou inválido.");
            }
            Pending.Remove(token);
        }
        else
        {
            throw new InvalidOperationException("Token não encontrado.");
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
            string toplevel = await Git(fullRepo, null, ct, "rev-parse", "--show-toplevel");
            if (!string.Equals(Path.GetFullPath(toplevel), fullRepo, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidOperationException("Not a git repository");

            branch = await Git(fullRepo, null, ct, "symbolic-ref", "--short", "HEAD");
            head = await Git(fullRepo, null, ct, "rev-parse", "HEAD");

            string gitDir = await Git(fullRepo, null, ct, "rev-parse", "--absolute-git-dir");
            var index = await Git(fullRepo, null, ct, "write-tree");
            bool isMerge = File.Exists(Path.Combine(gitDir, "MERGE_HEAD"));
            bool isCherry = File.Exists(Path.Combine(gitDir, "CHERRY_PICK_HEAD"));
            bool isRevert = File.Exists(Path.Combine(gitDir, "REVERT_HEAD"));
            bool isRebaseMerge = Directory.Exists(Path.Combine(gitDir, "rebase-merge"));
            bool isRebaseApply = Directory.Exists(Path.Combine(gitDir, "rebase-apply"));

            if (isMerge || isCherry || isRevert || isRebaseMerge || isRebaseApply)
                throw new InvalidOperationException("Repository in non-normal state");


            var headTree = await Git(fullRepo, null, ct, "rev-parse", "HEAD^{tree}");
            string tempPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            if (!intent.Commit)
            {
                // Only the existing commits go: what is loose in the checkout is neither committed nor in the way.
                tree = headTree;
            }
            else try
            {
                await Git(fullRepo, tempPath, ct, "read-tree", "HEAD");
                await Git(fullRepo, tempPath, ct, "add", "-A");
                tree = await Git(fullRepo, tempPath, ct, "write-tree");
                var rawFiles = await Git(fullRepo, tempPath, ct, "diff", "--cached", "--name-only", "-z", "HEAD");
                files = rawFiles.Split(new[] { (char)0 }, StringSplitOptions.RemoveEmptyEntries).ToList();
            }
            finally
            {
                File.Delete(tempPath);
            }

            remote = null;
            destination = null;
            if (push)
            {
                remote = await Git(fullRepo, null, ct, "rev-parse", "--abbrev-ref", "@{upstream}");
                if (remote != "origin/" + branch) throw new InvalidOperationException("Remote must be origin");
                destination = await Git(fullRepo, null, ct, "remote", "get-url", "--push", "--all", "origin");
            }

            var rawCommits = !push ? string.Empty : await Git(fullRepo, null, ct, "log", "--oneline", "@{upstream}..HEAD");
            commits = rawCommits.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();


            if (intent.Commit && index != tree && index != headTree) throw new InvalidOperationException("Mudanças no índice divergem das mudanças de trabalho ou HEAD.");
            if (push && (destination == null || destination.Contains('\n'))) throw new InvalidOperationException();
            return new GitPreview(fullRepo, branch, head, tree, files.ToArray(), remote, commits.ToArray(), push, index, destination);
        }
        catch (Exception ex) when (ex is not InvalidOperationException and not OperationCanceledException)
        {
            throw new InvalidOperationException("Failed to inspect repository", ex);
        }
    }

    private static async Task<string> Commit(GitPreview s, CancellationToken ct)
    {
        string hash = await Git(s.Repo, null, ct, "commit-tree", s.Tree, "-p", s.Head, "-m", "Commit local via Capataz");
        var refPath = "refs/heads/" + s.Branch;
        if (await Git(s.Repo, null, ct, "symbolic-ref", "HEAD") != refPath || await Git(s.Repo, null, ct, "write-tree") != s.Index)
        {
            throw new InvalidOperationException();
        }

        await Git(s.Repo, null, ct, "update-ref", refPath, hash, s.Head);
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
                partial = $"Erro durante o push: {ex.Message}";
            }
        }

        return new LocalGitResult(s.Branch, s.Files, s.Remote, s.Commits, null, commit, pushed, partial);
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
                return new LocalGitResult(s.Branch, s.Files, s.Remote, s.Commits, confirmation, null, false, null);
            }
            return await Confirm(s, request.Confirmation, ct);
        }
        finally
        {
            Gate.Release();
        }
    }
}
