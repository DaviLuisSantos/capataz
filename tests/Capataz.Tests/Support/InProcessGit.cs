using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using Capataz.Core.Git;
using LibGit2Sharp;
using GitObject = LibGit2Sharp.GitObject;

namespace Capataz.Tests.Support;

/// <summary>
/// Answers the git calls of <see cref="GitClient"/> inside the test process, on the same repositories on disk, with
/// LibGit2Sharp: starting git.exe costs over 100 ms on Windows and one job starts a hundred of them. Only the exact forms
/// below are answered; anything else, and anything out of the ordinary (a conflict, a dirty tree, an odd file name),
/// returns null and goes to the real git. <c>InProcessGitTests</c> compares the two. CAPATAZ_TEST_REAL_GIT=1 turns it off.
/// </summary>
internal static class InProcessGit
{
    private static readonly GitResult Ok = new(0, "", "");
    private static readonly ConcurrentDictionary<string, object> Gates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Asked of the real git once.</summary>
    private static readonly Lazy<GitResult?> Version = new(() =>
    {
        using var git = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", "--version")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
        var text = git?.StandardOutput.ReadToEnd();
        git?.WaitForExit();
        return git?.ExitCode == 0 ? Out(text!) : null;
    });

    [ModuleInitializer]
    internal static void Install()
    {
        // The tests block pool threads (in-memory servers, process waits, this class); the pool starts with one thread a
        // core and adds about one a second, and everything else queues meanwhile.
        ThreadPool.SetMinThreads(64, 64);
        if (Environment.GetEnvironmentVariable("CAPATAZ_TEST_REAL_GIT") != "1")
            GitClient.InProcess = TryRun;
    }

    internal static GitResult? TryRun(string directory, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? environment)
    {
        if (environment is { Count: > 0 } || Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL") is not null
            || Environment.GetEnvironmentVariable("GIT_DIR") is not null)
            return null;
        string? name = null, email = null;
        var i = 0;
        for (; i + 1 < args.Count && args[i] == "-c"; i += 2)
        {
            var setting = args[i + 1];
            if (setting.StartsWith("user.name=", StringComparison.Ordinal)) name = setting["user.name=".Length..];
            else if (setting.StartsWith("user.email=", StringComparison.Ordinal)) email = setting["user.email=".Length..];
            else if (setting is not ("commit.gpgsign=false" or "core.longpaths=true" or "core.quotepath=false")) return null;
        }
        var a = args.Skip(i).ToArray();
        if (a.Length == 0)
            return null;
        if (a is ["--version"])
            return Version.Value;
        try
        {
            if (Repository.Discover(directory) is not { } gitDirectory)
                return null;
            using var repo = new Repository(gitDirectory);
            if (repo.Info.IsBare)
                return null;
            var common = CommonDirectory(repo.Info.Path);
            // git itself takes locks and the product retries on them; here the calls on one repository just take turns.
            lock (Gates.GetOrAdd(common, _ => new object()))
                return Run(repo, common, a, name, email);
        }
        catch (Exception ex) when (ex is LibGit2SharpException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The real git decides what this is.
            return null;
        }
    }

    private static GitResult? Run(Repository repo, string common, string[] a, string? name, string? email) => a switch
    {
        ["config", "--get", var key] => Setting(common, key) is { } value ? Out(value + "\n") : new GitResult(1, "", ""),
        ["config", "-z", "--get-regexp", @"^user\.(name|email)$"] => Identity(common),

        ["rev-parse", "HEAD"] => repo.Head.Tip is { } tip ? Out(tip.Sha + "\n") : null,
        ["rev-parse", "--is-inside-work-tree", "--show-toplevel"] =>
            Out("true\n" + repo.Info.WorkingDirectory.Replace('\\', '/').TrimEnd('/') + "\n"),
        ["rev-parse", "--verify", "--quiet", "--end-of-options", var spec] => Verify(repo, spec),
        ["rev-parse", "--verify", "--quiet", var spec] when spec.StartsWith("refs/heads/", StringComparison.Ordinal) =>
            repo.Refs[spec] is null ? new GitResult(1, "", "") : Verify(repo, spec),
        ["rev-parse", "--verify", "--quiet", var spec] when spec.StartsWith("capataz/", StringComparison.Ordinal) =>
            repo.Refs["refs/" + spec] is null && repo.Refs["refs/tags/" + spec] is null && repo.Refs["refs/heads/" + spec] is null
                && repo.Refs["refs/remotes/" + spec] is null ? new GitResult(1, "", "") : Verify(repo, spec),
        ["for-each-ref", "--format=%(objectname) %(refname)", .. var names] => Refs(repo, names),
        ["update-ref", "-d", var target] when Internal(target) && repo.Refs[target] is not null => DropRef(repo, target),
        ["update-ref", var target, var commit] => SetRef(repo, target, commit, null),
        ["update-ref", var target, var commit, var old] => SetRef(repo, target, commit, old),

        ["symbolic-ref", "-q", "HEAD"] => repo.Info.IsHeadDetached ? new GitResult(1, "", "") : Out(repo.Head.CanonicalName + "\n"),
        ["symbolic-ref", "--quiet", "--short", "HEAD"] => repo.Info.IsHeadDetached ? new GitResult(1, "", "") : Out(repo.Head.FriendlyName + "\n"),

        ["merge-base", "--is-ancestor", var ancestor, var descendant] => IsAncestor(repo, ancestor, descendant),

        ["add", "-A"] => StageAll(repo),
        ["commit", "--quiet", "-m", var message] => Commit(repo, message, name, email, allowEmpty: false),
        ["commit", "--quiet", "--allow-empty", "-m", var message] => Commit(repo, message, name, email, allowEmpty: true),

        ["diff", "--cached", "--name-only"] when repo.Head.Tip is { } head =>
            Names(repo.Diff.Compare<TreeChanges>(head.Tree, DiffTargets.Index, null, null, Similarity(false)), "\n"),
        ["diff", "--name-only", "--diff-filter=U"] when repo.Index.IsFullyMerged => Ok,
        ["diff", "--name-only", "--no-renames", "-z", var from, var to] => Compare(repo, from, to, false) is { } c ? Names(c, "\0") : null,
        ["status", "--porcelain", "--untracked-files=no"] => Clean(repo, untracked: false),
        ["--no-optional-locks", "status", "--porcelain"] => Clean(repo, untracked: true),
        ["--no-optional-locks", "status", "--porcelain", "--untracked-files=all" or "--untracked-files=normal"] => Clean(repo, untracked: true),
        ["diff", "--name-status", "-M", var from, var to] => Compare(repo, from, to, true) is { } c ? NameStatus(c) : null,
        ["diff", var from, var to] when !from.StartsWith('-') && !to.StartsWith('-') => Patch(repo, from, to),

        ["ls-tree", "-r", "--name-only", var commit] => LsTree(repo, commit),

        ["reset", "--hard", "--quiet", var commit] => ResetHard(repo, commit),
        ["checkout", "--force", "--detach", "--quiet", var commit] => CheckoutDetached(repo, commit),
        ["checkout", "--quiet", "--detach", "--force", var commit] => CheckoutDetached(repo, commit),

        ["clean", "-fdxq", .. var excludes] => Clean(repo, excludes),
        ["clean", "--quiet", "-fdx"] => Clean(repo, []),

        ["branch", "-f", var branch, var commit] => SetBranch(repo, common, branch, commit),
        ["branch", "-D", var branch] => DeleteBranch(repo, common, branch),

        ["worktree", "add", "-b", var branch, var path, var commit] => AddWorktree(repo, common, path, commit, branch, create: true),
        ["worktree", "add", "--detach", var path, var commit] => AddWorktree(repo, common, path, commit, null, create: false),
        ["worktree", "add", var path, var branch] when !path.StartsWith('-') && repo.Branches[branch] is { IsRemote: false }
            && !IsCheckedOut(common, branch) => AddWorktree(repo, common, path, branch, branch, create: false),
        ["worktree", "prune"] => Prune(common),
        ["worktree", "unlock", var path] => Unlock(common, path),

        ["merge", "--no-edit", "--no-stat", "--end-of-options", var branch] => Merge(repo, branch, name, email, commit: true),
        ["merge", "--no-commit", "--no-ff", "--no-stat", "--end-of-options", var branch] => Merge(repo, branch, name, email, commit: false),
        _ => null,
    };

    private static GitResult Out(string text) => new(0, text, "");

    /// <summary>git quotes names with anything else in them.</summary>
    private static bool Plain(string path) => path.All(c => c is > ' ' and < (char)127 and not ('"' or '\\') || c == ' ');

    private static string CommonDirectory(string gitDirectory)
    {
        var file = Path.Combine(gitDirectory, "commondir");
        var path = File.Exists(file) ? Path.GetFullPath(File.ReadAllText(file).Trim(), Path.GetFullPath(gitDirectory)) : Path.GetFullPath(gitDirectory);
        return Path.TrimEndingDirectorySeparator(path);
    }

    private static Commit? Peel(Repository repo, string spec)
    {
        if (spec.StartsWith('-') || spec.Contains(':'))
            return null;
        return repo.Lookup<GitObject>(spec)?.Peel<Commit>();
    }

    /// <summary>Read from the repository's own file: LibGit2Sharp misses it when opened on a linked worktree.</summary>
    private static string? Setting(string common, string key)
    {
        using var config = Configuration.BuildFrom(Path.Combine(common, "config"));
        return config.Get<string>(key)?.Value;
    }

    private static GitResult Identity(string common)
    {
        var text = new StringBuilder();
        foreach (var key in new[] { "user.name", "user.email" })
            if (Setting(common, key) is { } value)
                text.Append(key).Append('\n').Append(value).Append('\0');
        return text.Length > 0 ? Out(text.ToString()) : new GitResult(1, "", "");
    }

    private static GitResult? Verify(Repository repo, string spec) =>
        Peel(repo, spec) is { } commit ? Out(commit.Sha + "\n") : null;

    /// <summary>Not a branch: what git refuses for one that is checked out, or writes in its log, stays with git.</summary>
    private static bool Internal(string name) => name.StartsWith("refs/capataz/", StringComparison.Ordinal);

    private static GitResult? Refs(Repository repo, string[] names)
    {
        // A name with something under it is a folder to git, which lists what it has.
        if (names.Any(n => repo.Refs.FromGlob(n + "/*").Any()))
            return null;
        return Out(string.Concat(names.Order(StringComparer.Ordinal).Select(n => repo.Refs[n]).OfType<DirectReference>()
            .Select(r => $"{r.TargetIdentifier} {r.CanonicalName}\n")));
    }

    /// <param name="old">Where the ref has to be; empty when it may not exist; null for anywhere.</param>
    private static GitResult? SetRef(Repository repo, string name, string spec, string? old)
    {
        if (!Internal(name) || Peel(repo, spec) is not { } commit)
            return null;
        // git words the refusals.
        if (old is not null && (repo.Refs[name] as DirectReference)?.TargetIdentifier != (old.Length == 0 ? null : old))
            return null;
        repo.Refs.Add(name, commit.Id, allowOverwrite: true);
        return Ok;
    }

    private static GitResult DropRef(Repository repo, string name)
    {
        repo.Refs.Remove(name);
        return Ok;
    }

    private static GitResult? IsAncestor(Repository repo, string ancestor, string descendant)
    {
        if (Peel(repo, ancestor) is not { } first || Peel(repo, descendant) is not { } second)
            return null;
        return repo.ObjectDatabase.FindMergeBase(first, second)?.Sha == first.Sha ? Ok : new GitResult(1, "", "");
    }

    private static GitResult StageAll(Repository repo)
    {
        Commands.Stage(repo, "*");
        return Ok;
    }

    private static GitResult? Commit(Repository repo, string message, string? name, string? email, bool allowEmpty)
    {
        if (name is null || email is null || HasHooks(repo) || !repo.Index.IsFullyMerged)
            return null;
        var who = new Signature(name, email, DateTimeOffset.Now);
        // git strips trailing blanks and repeated blank lines, and ends the message with one line break.
        repo.Commit(message, who, who, new CommitOptions { AllowEmptyCommit = allowEmpty || repo.Info.CurrentOperation == CurrentOperation.Merge, PrettifyMessage = true, CommentaryChar = '\u0001' });
        return Ok;
    }

    private static bool HasHooks(Repository repo)
    {
        var common = CommonDirectory(repo.Info.Path);
        if (Setting(common, "core.hooksPath") is not null)
            return true;
        var hooks = Path.Combine(common, "hooks");
        return Directory.Exists(hooks) && Directory.EnumerateFiles(hooks).Any(f => !f.EndsWith(".sample", StringComparison.Ordinal));
    }

    private static CompareOptions Similarity(bool renames) =>
        new() { Similarity = renames ? SimilarityOptions.Renames : SimilarityOptions.None };

    private static TreeChanges? Compare(Repository repo, string from, string to, bool renames) =>
        Peel(repo, from) is { } first && Peel(repo, to) is { } second
            ? repo.Diff.Compare<TreeChanges>(first.Tree, second.Tree, Similarity(renames))
            : null;

    private static GitResult? Names(TreeChanges changes, string separator)
    {
        var paths = changes.Select(c => c.Path.Replace('\\', '/')).Order(StringComparer.Ordinal).ToList();
        if (separator == "\n" && !paths.All(Plain))
            return null;
        return Out(string.Concat(paths.Select(p => p + separator)));
    }

    private static GitResult? NameStatus(TreeChanges changes)
    {
        var text = new StringBuilder();
        foreach (var change in changes.OrderBy(c => c.Path, StringComparer.Ordinal))
        {
            var letter = change.Status switch { ChangeKind.Added => "A", ChangeKind.Deleted => "D", ChangeKind.Modified => "M", _ => null };
            // A rename carries a similarity score that only git computes its own way.
            if (letter is null || !Plain(change.Path))
                return null;
            text.Append(letter).Append('\t').Append(change.Path.Replace('\\', '/')).Append('\n');
        }
        return Out(text.ToString());
    }

    private static GitResult? Patch(Repository repo, string from, string to)
    {
        if (Compare(repo, from, to, true) is not { } changes
            || changes.Any(c => c.Status is not (ChangeKind.Added or ChangeKind.Deleted or ChangeKind.Modified) || !Plain(c.Path)))
            return null;
        using var patch = repo.Diff.Compare<Patch>(Peel(repo, from)!.Tree, Peel(repo, to)!.Tree, Similarity(false));
        return patch.Any(p => p.IsBinaryComparison) ? null : Out(patch.Content);
    }

    private static GitResult? LsTree(Repository repo, string spec)
    {
        if (Peel(repo, spec) is not { } commit)
            return null;
        var paths = new List<string>();
        void Walk(Tree tree, string prefix)
        {
            foreach (var entry in tree)
            {
                if (entry.TargetType == TreeEntryTargetType.Tree)
                    Walk((Tree)entry.Target, prefix + entry.Name + "/");
                else
                    paths.Add(prefix + entry.Name);
            }
        }
        Walk(commit.Tree, "");
        return paths.All(Plain) ? Out(string.Concat(paths.Order(StringComparer.Ordinal).Select(p => p + "\n"))) : null;
    }

    private static GitResult? ResetHard(Repository repo, string spec)
    {
        if (Peel(repo, spec) is not { } commit)
            return null;
        repo.Reset(ResetMode.Hard, commit);
        return Ok;
    }

    private static GitResult? CheckoutDetached(Repository repo, string spec)
    {
        if (Peel(repo, spec) is not { } commit || repo.Info.CurrentOperation != CurrentOperation.None || HasHooks(repo))
            return null;
        Commands.Checkout(repo, commit, new CheckoutOptions { CheckoutModifiers = CheckoutModifiers.Force });
        return Ok;
    }

    /// <summary>The status of a clean tree is empty; the listing of a dirty one is git's.</summary>
    private static GitResult? Clean(Repository repo, bool untracked) =>
        repo.Info.CurrentOperation == CurrentOperation.None
        && !repo.RetrieveStatus(new StatusOptions { IncludeIgnored = false, IncludeUntracked = untracked }).IsDirty ? Ok : null;

    private static GitResult? Clean(Repository repo, string[] excludes)
    {
        var kept = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < excludes.Length; i += 2)
        {
            // Only names without wildcards: they match a file or folder of that name at any depth.
            if (excludes[i] != "-e" || i + 1 >= excludes.Length || excludes[i + 1].AsSpan().ContainsAny("*?[/!\\"))
                return null;
            kept.Add(excludes[i + 1]);
        }
        var root = repo.Info.WorkingDirectory;
        var tracked = repo.Index.Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = new List<string>();
        var folders = new List<string>();
        // False when there is something git treats in its own way: a repository inside this one, or a link.
        bool Walk(DirectoryInfo folder, string prefix)
        {
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                if (prefix.Length == 0 && entry.Name == ".git" || kept.Contains(entry.Name) && !tracked.Contains(prefix + entry.Name))
                    continue;
                if (entry.Name == ".git" || entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return false;
                if (entry is DirectoryInfo inner)
                {
                    if (!Walk(inner, prefix + entry.Name + "/"))
                        return false;
                    folders.Add(entry.FullName);
                }
                else if (!tracked.Contains(prefix + entry.Name))
                    files.Add(entry.FullName);
            }
            return true;
        }
        if (!Walk(new DirectoryInfo(root), ""))
            return null;
        foreach (var file in files)
        {
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }
        foreach (var folder in folders.Where(f => !Directory.EnumerateFileSystemEntries(f).Any()))
            Directory.Delete(folder);
        return Ok;
    }

    /// <summary>The branch checked out in the main worktree or in a linked one.</summary>
    private static bool IsCheckedOut(string common, string branch)
    {
        var line = "ref: refs/heads/" + branch;
        var heads = new List<string> { Path.Combine(common, "HEAD") };
        var worktrees = Path.Combine(common, "worktrees");
        if (Directory.Exists(worktrees))
            heads.AddRange(Directory.EnumerateDirectories(worktrees).Select(d => Path.Combine(d, "HEAD")));
        return heads.Any(h => File.Exists(h) && File.ReadAllText(h).Trim() == line);
    }

    private static GitResult? SetBranch(Repository repo, string common, string branch, string spec)
    {
        if (Peel(repo, spec) is not { } commit || branch.StartsWith('-') || IsCheckedOut(common, branch))
            return null;
        repo.Branches.Add(branch, commit, allowOverwrite: true);
        return Ok;
    }

    private static GitResult? DeleteBranch(Repository repo, string common, string branch)
    {
        if (repo.Branches[branch] is not { IsRemote: false } found || IsCheckedOut(common, branch))
            return null;
        var sha = found.Tip.Sha;
        repo.Branches.Remove(found);
        return Out($"Deleted branch {branch} (was {sha[..7]}).\n");
    }

    private static GitResult? AddWorktree(Repository repo, string common, string path, string spec, string? branch, bool create)
    {
        if (Peel(repo, spec) is not { } commit || HasHooks(repo) || File.Exists(path)
            || (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
            || (create && (repo.Branches[branch!] is not null || !Reference.IsValidName("refs/heads/" + branch))))
            return null;
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var worktrees = Path.Combine(common, "worktrees");
        // Past 260 characters it takes git's core.longpaths.
        if (Registered(common, path) is not null || repo.Index.Any(e => path.Length + e.Path.Length > 240) || path.Length > 200)
            return null;
        if (create)
            repo.Refs.Add("refs/heads/" + branch, commit.Id);

        // The registration as git writes it (gitrepository-layout).
        var name = Path.GetFileName(path);
        var admin = Path.Combine(worktrees, name);
        for (var n = 1; Directory.Exists(admin); n++)
            admin = Path.Combine(worktrees, name + n);
        Directory.CreateDirectory(admin);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(admin, "commondir"), "../..\n");
        File.WriteAllText(Path.Combine(admin, "gitdir"), path.Replace('\\', '/') + "/.git\n");
        File.WriteAllText(Path.Combine(admin, "HEAD"), branch is null ? commit.Sha + "\n" : $"ref: refs/heads/{branch}\n");
        File.WriteAllText(Path.Combine(path, ".git"), $"gitdir: {admin.Replace('\\', '/')}\n");
        try
        {
            using var worktree = new Repository(path);
            worktree.Reset(ResetMode.Hard, commit);
        }
        catch
        {
            // Leaves nothing in the way of the real git, which gets the call next.
            TempDir.Delete(path);
            Directory.Delete(admin, recursive: true);
            if (create)
                repo.Refs.Remove("refs/heads/" + branch);
            throw;
        }
        return Out($"HEAD is now at {commit.Sha[..7]} {commit.MessageShort}\n");
    }

    private static string? Registered(string common, string path)
    {
        var worktrees = Path.Combine(common, "worktrees");
        if (!Directory.Exists(worktrees))
            return null;
        var dotGit = Path.GetFullPath(Path.Combine(path, ".git"));
        return Directory.EnumerateDirectories(worktrees).FirstOrDefault(admin =>
            File.Exists(Path.Combine(admin, "gitdir"))
            && string.Equals(Path.GetFullPath(File.ReadAllText(Path.Combine(admin, "gitdir")).Trim(), admin), dotGit, StringComparison.OrdinalIgnoreCase));
    }

    private static GitResult? Prune(string common)
    {
        var worktrees = Path.Combine(common, "worktrees");
        if (!Directory.Exists(worktrees))
            return Ok;
        foreach (var admin in Directory.EnumerateDirectories(worktrees))
        {
            if (File.Exists(Path.Combine(admin, "locked")))
                continue;
            var back = Path.Combine(admin, "gitdir");
            // Half-made or odd registrations are for git to judge.
            if (!File.Exists(back))
                return null;
            if (!File.Exists(Path.GetFullPath(File.ReadAllText(back).Trim(), admin)))
                Directory.Delete(admin, recursive: true);
        }
        if (!Directory.EnumerateFileSystemEntries(worktrees).Any())
            Directory.Delete(worktrees);
        return Ok;
    }

    private static GitResult? Unlock(string common, string path)
    {
        if (!Path.IsPathFullyQualified(path))
            return null;
        if (Registered(common, path) is not { } admin)
            return new GitResult(128, "", $"fatal: '{path}' is not a working tree\n");
        if (!File.Exists(Path.Combine(admin, "locked")))
            return null;
        File.Delete(Path.Combine(admin, "locked"));
        return Ok;
    }

    private static GitResult? Merge(Repository repo, string branch, string? name, string? email, bool commit)
    {
        if (name is null || email is null || repo.Head.Tip is not { } head || Peel(repo, branch) is not { } other
            || HasHooks(repo) || repo.Info.CurrentOperation != CurrentOperation.None
            || repo.RetrieveStatus(new StatusOptions { IncludeIgnored = false }).IsDirty
            || repo.ObjectDatabase.FindMergeBase(head, other) is not { } found)
            return null;
        // What git answers by itself: nothing to merge, or a conflict with its markers.
        if (found.Sha == other.Sha || !repo.ObjectDatabase.CanMergeWithoutConflict(head, other))
            return null;
        // The message names the branch; only a plain local branch or the internal ref of a job is worded here.
        var internalRef = repo.Refs["refs/" + branch] is not null && Internal("refs/" + branch);
        if (!internalRef && repo.Branches[branch] is not { IsRemote: false })
            return null;
        var who = new Signature(name, email, DateTimeOffset.Now);
        if (commit && found.Sha == head.Sha)
        {
            repo.Merge(other, who, new MergeOptions { FastForwardStrategy = FastForwardStrategy.FastForwardOnly });
            return Ok;
        }
        repo.Merge(other, who, new MergeOptions { FastForwardStrategy = FastForwardStrategy.NoFastForward, CommitOnSuccess = false });
        var into = repo.Info.IsHeadDetached ? " into HEAD" : repo.Head.FriendlyName is "main" or "master" ? "" : $" into {repo.Head.FriendlyName}";
        var message = $"Merge {(internalRef ? "commit" : "branch")} '{branch}'{into}\n";
        if (commit)
            repo.Commit(message, who, who, new CommitOptions { AllowEmptyCommit = true });
        else
            File.WriteAllText(Path.Combine(repo.Info.Path, "MERGE_MSG"), message);
        return Ok;
    }
}
