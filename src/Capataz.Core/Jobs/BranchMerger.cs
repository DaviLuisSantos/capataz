using Capataz.Core.Api;
using Capataz.Core.Git;

namespace Capataz.Core.Jobs;

/// <summary>
/// Merges a branch into the branch checked out in the user's repository. This is the only place that touches the user's
/// branch: when the user asks for it, or on its own for a project that turned the automatic merge on.
/// </summary>
public sealed class BranchMerger(GitClient git)
{
    // One merge at a time: two merges into the same working tree would trample each other.
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <param name="testedBase">
    /// Set by the automatic merge: it only runs while the checkout still has the content the job started from, so that
    /// what lands is exactly what was tested and nothing left unmerged by an earlier job goes along.
    /// </param>
    /// <param name="keepIgnored">
    /// For a branch with files the repository ignores: git writes over an ignored file without a word, so one the merge would
    /// touch is kept beside the new one, and a file that cannot be replaced stops the merge before it starts.
    /// </param>
    /// <param name="verifiedBase">
    /// The commit of the user's branch the job was last verified with: when that branch has other commits since, the merge is
    /// refused as <see cref="MergeStatuses.Outdated"/>, since nothing tested the two together. Null does not look.
    /// </param>
    public async Task<MergeResponse> MergeAsync(
        string repo, string branch, string jobId, CancellationToken ct, string? testedBase = null, bool keepIgnored = false,
        string? verifiedBase = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!keepIgnored)
                return await MergeCoreAsync(repo, branch, jobId, testedBase, verifiedBase, null, ct).ConfigureAwait(false);

            var aside = new List<SetAside>();
            MergeResponse result;
            try
            {
                result = await MergeCoreAsync(repo, branch, jobId, testedBase, verifiedBase, aside, ct).ConfigureAwait(false);
            }
            catch (LockedFilesException e)
            {
                result = new MergeResponse(MergeStatuses.Locked, branch, null,
                    $"Merging {branch} cannot replace: {string.Join(", ", e.Files)}. Another program has it open: close it and merge again. Nothing was changed.");
            }
            catch (Exception e)
            {
                if (PutBack(repo, aside, merged: false) is { Length: > 0 } left)
                    throw new GitException($"{e.Message}{left}");
                throw;
            }
            var kept = PutBack(repo, aside, merged: result.Status == MergeStatuses.Merged);
            if (kept.Length == 0)
                return result;
            var message = result.Status == MergeStatuses.Merged ? result.Message : result.Message.Replace(" Nothing was changed.", "");
            return result with { Message = message + kept };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <param name="Same">The merge brings this very content, so after it there is nothing to keep.</param>
    private sealed record SetAside(string Name, string Kept, bool Same);

    private sealed class LockedFilesException(IReadOnlyList<string> files) : Exception
    {
        public IReadOnlyList<string> Files => files;
    }

    /// <summary>
    /// Gives each file or folder set aside its name again where the merge left that name free; a folder that git restored in
    /// part gets the rest back. Returns what to say of the others, starting with a space; empty when there is nothing to say.
    /// </summary>
    private static string PutBack(string repo, IReadOnlyList<SetAside> aside, bool merged)
    {
        var kept = new List<string>();
        var failed = new List<string>();
        foreach (var (name, other, same) in aside)
            try
            {
                if (!Path.Exists(Path.Combine(repo, name)))
                    Move(Path.Combine(repo, other), Path.Combine(repo, name));
                else if (merged && same)
                    File.Delete(Path.Combine(repo, other));
                else if (merged || !Refill(Path.Combine(repo, other), Path.Combine(repo, name)))
                    kept.Add(other);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failed.Add($"{other} ({e.Message.TrimEnd('.')})");
            }
        return (kept.Count > 0 ? $" What was there was kept as {string.Join(", ", kept)}." : "")
            + (failed.Count > 0 ? $" These could not get their name back: {string.Join(", ", failed)}." : "");
    }

    /// <summary>
    /// Moves to <paramref name="to"/> what it does not have of the folder <paramref name="from"/>, and deletes what is the same
    /// in both. True when nothing is left; false, too, when these are not two folders.
    /// </summary>
    private static bool Refill(string from, string to)
    {
        if (!IsFolder(from) || !IsFolder(to))
            return false;
        foreach (var entry in Directory.GetFileSystemEntries(from))
        {
            var target = Path.Combine(to, Path.GetFileName(entry));
            if (!Path.Exists(target))
                Move(entry, target);
            else if (File.Exists(entry) && File.Exists(target) && new FileInfo(entry).Length == new FileInfo(target).Length
                && File.ReadAllBytes(entry).AsSpan().SequenceEqual(File.ReadAllBytes(target)))
                File.Delete(entry);
            else
                Refill(entry, target);
        }
        if (Directory.EnumerateFileSystemEntries(from).Any())
            return false;
        Directory.Delete(from);
        return true;

        // What a link leads to is not looked into.
        static bool IsFolder(string path) =>
            Directory.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
    }

    /// <summary>
    /// Renames the ignored files of the folder that writing <paramref name="written"/> would replace, and the folders with
    /// ignored files that are where one of them goes: git deletes these with all they have. Throws when one of those or of
    /// <paramref name="changed"/> is held by another program; what was renamed until then is in <paramref name="aside"/>.
    /// </summary>
    /// <param name="written">Paths the merge writes and HEAD does not have.</param>
    /// <param name="changed">Paths of HEAD the merge changes or deletes.</param>
    private async Task SetAsideAsync(string repo, string tree, IEnumerable<string> written, IEnumerable<string> changed,
        List<SetAside> aside, CancellationToken ct)
    {
        var paths = written.ToList();
        // What is kept must not take a name the merge writes: it would be replaced after all.
        var taken = paths.SelectMany(WithParents).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ignored = new List<string>();
        foreach (var path in paths.SelectMany(WithParents).Distinct(StringComparer.Ordinal))
            if (File.Exists(Path.Combine(repo, path))
                && (await git.RunAsync(repo, ["check-ignore", "-q", "--", path], ct).ConfigureAwait(false)).Success)
                ignored.Add(path);

        var locked = ignored.Concat(changed.Where(p => File.Exists(Path.Combine(repo, p)))).Where(p => !CanMove(p, p)).ToList();
        if (locked.Count > 0)
            throw new LockedFilesException(locked);

        // Without case, as the folder is found on Windows: "Novo.md" goes where "novo.md" is.
        foreach (var path in paths)
            if (Directory.Exists(Path.Combine(repo, path))
                && (await git.RunCheckedAsync(repo, ["ls-files", "--others", "--ignored", "--exclude-standard", "-z", "--", $":(icase,literal){path}"], ct)
                    .ConfigureAwait(false)).Length > 0)
                ignored.Add(path);

        foreach (var name in ignored)
        {
            var there = await git.RunAsync(repo, ["hash-object", "--", name], ct).ConfigureAwait(false);
            var coming = await git.RunAsync(repo, ["rev-parse", "--verify", "--quiet", $"{tree}:{name}"], ct).ConfigureAwait(false);
            var extension = Path.GetExtension(name);
            var stem = name[..^extension.Length];
            var kept = $"{stem}.anterior{extension}";
            for (var n = 2; taken.Contains(kept) || Path.Exists(Path.Combine(repo, kept)); n++)
                kept = $"{stem}.anterior-{n}{extension}";
            if (!CanMove(name, kept))
                throw new LockedFilesException([name]);
            aside.Add(new SetAside(name, kept, there.Success && coming.Success && there.StdOut.Trim() == coming.StdOut.Trim()));
        }

        // Renaming to its own name changes nothing, and fails for a file another program holds.
        bool CanMove(string from, string to)
        {
            try
            {
                Move(Path.Combine(repo, from), Path.Combine(repo, to));
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        // An ignored file can have the name of a folder the merge creates.
        static IEnumerable<string> WithParents(string path)
        {
            for (var slash = path.IndexOf('/'); slash > 0; slash = path.IndexOf('/', slash + 1))
                yield return path[..slash];
            yield return path;
        }
    }

    private static void Move(string from, string to)
    {
        if (Directory.Exists(from))
            Directory.Move(from, to);
        else
            File.Move(from, to);
    }

    private async Task<IReadOnlyList<string>> NamesAsync(string repo, CancellationToken ct, params string[] range) =>
        (await git.RunCheckedAsync(repo, ["diff", "--name-only", "--no-renames", "-z", .. range, "--"], ct).ConfigureAwait(false))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private async Task<MergeResponse> MergeCoreAsync(
        string repo, string branch, string jobId, string? testedBase, string? verifiedBase, List<SetAside>? aside, CancellationToken ct)
    {
        var head = await git.RunAsync(repo, ["symbolic-ref", "--quiet", "--short", "HEAD"], ct).ConfigureAwait(false);
        if (!head.Success || string.IsNullOrWhiteSpace(head.StdOut))
            return new MergeResponse(MergeStatuses.Detached, branch, null, "The repository is on a detached HEAD; check out a branch first.");
        var current = head.StdOut.Trim();

        // A merge of this job already in the branch, of the same content: after a crash between the merge and its
        // event, a resumed job rebuilds its integration branch (another commit, same files) and is merged once only.
        if (await EarlierMergeAsync(repo, branch, jobId, ct).ConfigureAwait(false) is { } earlier)
            return new MergeResponse(MergeStatuses.Merged, branch, earlier,
                $"{branch} was already merged into {current} ({earlier[..Math.Min(10, earlier.Length)]}); nothing was changed.");

        if (await SnapshotUnderAsync(repo, branch, ct).ConfigureAwait(false) is { } snapshot)
            return await LandAsync(repo, current, branch, jobId, snapshot, testedBase is not null, verifiedBase, aside, ct).ConfigureAwait(false);

        // Untracked files do not block a merge of other paths; git itself refuses if one would be overwritten.
        var status = await git.RunCheckedAsync(repo, ["status", "--porcelain", "--untracked-files=no"], ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(status))
            return new MergeResponse(MergeStatuses.Dirty, branch, null, $"The working tree of '{current}' has uncommitted changes; commit or stash them first.");

        if (testedBase is not null && !await HasContentOfAsync(repo, testedBase, ct).ConfigureAwait(false))
            return new MergeResponse(MergeStatuses.Skipped, branch, null,
                $"'{current}' is not where this job started: it has new commits, or earlier work of the thread is not merged.");

        if (verifiedBase is not null && await AdvancedAsync(repo, verifiedBase, branch, ct).ConfigureAwait(false))
            return Outdated(branch, current);

        if (aside is not null)
        {
            // Not only what the branch added: a file it changed and HEAD stopped tracking is written over by the conflict.
            var brought = await NamesAsync(repo, ct, "--diff-filter=d", $"HEAD...{branch}").ConfigureAwait(false);
            var missing = await NamesAsync(repo, ct, "--diff-filter=A", "HEAD", branch).ConfigureAwait(false);
            var touched = await NamesAsync(repo, ct, $"HEAD...{branch}").ConfigureAwait(false);
            var different = await NamesAsync(repo, ct, "--diff-filter=a", "HEAD", branch).ConfigureAwait(false);
            await SetAsideAsync(repo, branch, brought.Intersect(missing, StringComparer.Ordinal),
                touched.Intersect(different, StringComparer.Ordinal), aside, ct).ConfigureAwait(false);
        }

        var message = $"Merge {branch} {JobKey(jobId)}";
        var merge = await git.RunAsync(repo, [.. (await GitIdentity.ResolveAsync(git, repo, ct).ConfigureAwait(false)).Config,
            "merge", "--no-ff", "-m", message, "--end-of-options", branch], ct).ConfigureAwait(false);
        if (merge.Success)
        {
            var commit = (await git.RunCheckedAsync(repo, ["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Trim();
            return new MergeResponse(MergeStatuses.Merged, branch, commit, $"Merged {branch} into {current}.");
        }

        var unmerged = await git.RunAsync(repo, ["diff", "--name-only", "--diff-filter=U"], ct).ConfigureAwait(false);
        // The abort must run even when the request was cancelled, so the repository is never left mid-merge.
        await git.RunAsync(repo, ["merge", "--abort"], CancellationToken.None).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(unmerged.StdOut))
            throw new GitException($"git merge {branch} failed ({merge.ExitCode}): {merge.StdErr.Trim()} {merge.StdOut.Trim()}".Trim());

        var files = unmerged.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new MergeResponse(MergeStatuses.Conflict, branch, null,
            $"Merging {branch} into {current} conflicts in: {string.Join(", ", files)}. Nothing was changed.");
    }

    /// <summary>Names, in the commit that landed a job, the tip of the branch whose work it brought.</summary>
    private const string LandedTrailer = "Capataz-Landed";

    /// <summary>
    /// The snapshot of uncommitted changes (<see cref="WorkingSnapshot"/>) that <paramref name="branch"/> stands on and
    /// HEAD does not have; null for a branch that started from a commit.
    /// </summary>
    private async Task<string?> SnapshotUnderAsync(string repo, string branch, CancellationToken ct)
    {
        var found = await git.RunAsync(repo,
            ["log", "--fixed-strings", $"--grep={WorkingSnapshot.Subject}", "--format=%H", "-n", "1", branch, "--not", "HEAD", "--"], ct).ConfigureAwait(false);
        return found.Success && found.StdOut.Trim() is { Length: > 0 } commit ? commit : null;
    }

    /// <summary>
    /// Brings a branch that stands on <paramref name="snapshot"/>. A git merge would commit the user's uncommitted
    /// changes with it, so the work is applied instead: what the branch changed since the snapshot becomes one commit on
    /// HEAD and the same changes are merged into the files of the folder. The user's changes stay as they were.
    /// </summary>
    private async Task<MergeResponse> LandAsync(
        string repo, string current, string branch, string jobId, string snapshot, bool automatic, string? verifiedBase,
        List<SetAside>? aside, CancellationToken ct)
    {
        var head = (await git.RunCheckedAsync(repo, ["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Trim();
        var tip = (await git.RunCheckedAsync(repo, ["rev-parse", "--verify", "--end-of-options", $"{branch}^{{commit}}"], ct).ConfigureAwait(false)).Trim();
        var landed = await LandedAsync(repo, ct).ConfigureAwait(false);

        foreach (var earlier in landed.Where(l => l.Message.Contains(JobKey(jobId), StringComparison.Ordinal)))
            if ((await git.RunAsync(repo, ["diff", "--quiet", earlier.Tip, tip, "--"], ct).ConfigureAwait(false)).Success)
                return new MergeResponse(MergeStatuses.Merged, branch, earlier.Commit,
                    $"{branch} was already merged into {current} ({earlier.Commit[..Math.Min(10, earlier.Commit.Length)]}); nothing was changed.");

        // What the job was tested with includes changes that are not committed: only the user decides that it lands.
        if (automatic)
            return new MergeResponse(MergeStatuses.Skipped, branch, null,
                "This job started from uncommitted changes, so it was tested together with them; merge it yourself.");

        if (!string.IsNullOrWhiteSpace(await git.RunCheckedAsync(repo, ["ls-files", "--unmerged"], ct).ConfigureAwait(false)))
            return new MergeResponse(MergeStatuses.Dirty, branch, null, $"'{current}' has unresolved conflicts; finish or abort that merge first.");

        // A continuation of a job that already landed brings only what came after that job.
        var since = snapshot;
        foreach (var earlier in landed)
            if ((await git.RunAsync(repo, ["merge-base", "--is-ancestor", earlier.Tip, tip], ct).ConfigureAwait(false)).Success)
            {
                since = earlier.Tip;
                break;
            }

        // The commit that landed the job this one continues is not news to it.
        if (verifiedBase is not null && !landed.Any(l => l.Commit == head && l.Tip == since)
            && await AdvancedAsync(repo, verifiedBase, tip, ct).ConfigureAwait(false))
            return Outdated(branch, current);

        var (committed, conflicts) = await MergeTreeAsync(repo, since, head, tip, ct).ConfigureAwait(false);
        if (conflicts.Count > 0)
            return LandingConflict(branch, current, conflicts);
        if (committed == (await git.RunCheckedAsync(repo, ["rev-parse", $"{head}^{{tree}}"], ct).ConfigureAwait(false)).Trim())
            return new MergeResponse(MergeStatuses.Merged, branch, head, $"{current} already has the work of {branch}.");

        using var index = new TemporaryIndex(git, repo);
        var folder = await index.WriteWorkingTreeAsync(ct).ConfigureAwait(false);
        var identity = (await GitIdentity.ResolveAsync(git, repo, ct).ConfigureAwait(false)).Config;
        async Task<string> CommitAsync(string tree, string message) =>
            (await git.RunCheckedAsync(repo, [.. identity, "-c", "commit.gpgsign=false", "commit-tree", tree, "-p", head, "-m", message], ct).ConfigureAwait(false)).Trim();

        var (merged, folderConflicts) = await MergeTreeAsync(repo, since, await CommitAsync(folder, "capataz: folder"), tip, ct).ConfigureAwait(false);
        if (folderConflicts.Count > 0)
            return LandingConflict(branch, current, folderConflicts);

        var commit = await CommitAsync(committed, $"Merge {branch} {JobKey(jobId)}\n\n{LandedTrailer}: {tip}");

        if (aside is not null)
            await SetAsideAsync(repo, merged, await NamesAsync(repo, ct, "--diff-filter=A", folder, merged).ConfigureAwait(false),
                await NamesAsync(repo, ct, "--diff-filter=a", folder, merged).ConfigureAwait(false), aside, ct).ConfigureAwait(false);

        // git checks every file before it writes any: a file edited since the tree above was read stops the whole update.
        await index.RunAsync(["read-tree", "-m", "-u", folder, merged], ct).ConfigureAwait(false);
        var moved = await git.RunAsync(repo, ["update-ref", "-m", $"capataz: merge {branch}", "HEAD", commit, head], CancellationToken.None).ConfigureAwait(false);
        if (!moved.Success)
        {
            await index.RunAsync(["read-tree", "-m", "-u", merged, folder], CancellationToken.None).ConfigureAwait(false);
            throw new GitException($"git update-ref failed ({moved.ExitCode}): {moved.StdErr.Trim()}");
        }

        // The index follows HEAD only in the paths of the work: what the user had staged elsewhere stays staged.
        var paths = (await git.RunCheckedAsync(repo, ["diff", "--name-only", "--no-renames", "-z", head, commit], CancellationToken.None).ConfigureAwait(false))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        foreach (var chunk in paths.Chunk(100))
            await git.RunCheckedAsync(repo, ["--literal-pathspecs", "reset", "-q", commit, "--", .. chunk], CancellationToken.None).ConfigureAwait(false);

        return new MergeResponse(MergeStatuses.Merged, branch, commit, $"Merged {branch} into {current}. Your uncommitted changes were left uncommitted.");
    }

    /// <summary>HEAD has commits <paramref name="branch"/> does not, and not only the merge of the very content the job started from.</summary>
    private async Task<bool> AdvancedAsync(string repo, string verifiedBase, string branch, CancellationToken ct) =>
        !(await git.RunAsync(repo, ["merge-base", "--is-ancestor", "HEAD", branch], ct).ConfigureAwait(false)).Success
        && !(await git.RunAsync(repo, ["diff", "--quiet", verifiedBase, "HEAD", "--"], ct).ConfigureAwait(false)).Success;

    private static MergeResponse Outdated(string branch, string current) =>
        new(MergeStatuses.Outdated, branch, null,
            $"'{current}' has commits this job was not verified with: update the job with the base and merge again. Nothing was changed.");

    private static MergeResponse LandingConflict(string branch, string current, IReadOnlyList<string> files) =>
        new(MergeStatuses.Conflict, branch, null,
            $"Merging {branch} into {current} conflicts in: {string.Join(", ", files)}. The job changed the same lines as your uncommitted changes: commit them and merge again. Nothing was changed.");

    private async Task<(string Tree, IReadOnlyList<string> Conflicts)> MergeTreeAsync(
        string repo, string mergeBase, string ours, string theirs, CancellationToken ct)
    {
        var result = await git.RunAsync(repo,
            ["merge-tree", "--write-tree", "--name-only", "--no-messages", "-z", $"--merge-base={mergeBase}", ours, theirs], ct).ConfigureAwait(false);
        if (result.ExitCode is not (0 or 1))
            throw new GitException($"git merge-tree failed ({result.ExitCode}): {result.StdErr.Trim()}");
        var parts = result.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return (parts[0].Trim(), result.ExitCode == 0 ? [] : parts[1..]);
    }

    /// <summary>The commits in HEAD that landed a job, newest first, with the branch tip each one brought.</summary>
    private async Task<IReadOnlyList<(string Commit, string Tip, string Message)>> LandedAsync(string repo, CancellationToken ct)
    {
        var log = await git.RunCheckedAsync(repo,
            ["log", "--fixed-strings", $"--grep={LandedTrailer}: ", "--format=%H%x1f%(trailers:key=" + LandedTrailer + ",valueonly,separator=%x2c)%x1f%s%x1e", "HEAD", "--"], ct).ConfigureAwait(false);
        return [.. log.Split('\x1e', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(entry => entry.Split('\x1f'))
            .Where(f => f.Length == 3 && f[1].Trim().Length > 0)
            .Select(f => (f[0].Trim(), f[1].Trim(), f[2]))];
    }

    /// <summary>The message every merge of a job writes; also the key that finds an earlier merge of the job.</summary>
    internal static string JobKey(string jobId) => $"(Capataz job {jobId})";

    /// <summary>
    /// The newest merge commit in HEAD's history written for <paramref name="jobId"/> whose merged side has the same
    /// files as <paramref name="branch"/>; null when there is none.
    /// </summary>
    private async Task<string?> EarlierMergeAsync(string repo, string branch, string jobId, CancellationToken ct)
    {
        var found = await git.RunAsync(repo,
            ["log", "--merges", "--fixed-strings", $"--grep={JobKey(jobId)}", "--format=%H", "-n", "1", "HEAD", "--"], ct).ConfigureAwait(false);
        var commit = found.Success ? found.StdOut.Trim() : "";
        if (commit.Length == 0)
            return null;
        var same = await git.RunAsync(repo, ["diff", "--quiet", "--end-of-options", $"{commit}^2", branch, "--"], ct).ConfigureAwait(false);
        return same.Success ? commit : null;
    }

    /// <summary>HEAD contains <paramref name="commit"/> and has the same files.</summary>
    private async Task<bool> HasContentOfAsync(string repo, string commit, CancellationToken ct) =>
        (await git.RunAsync(repo, ["merge-base", "--is-ancestor", commit, "HEAD"], ct).ConfigureAwait(false)).Success
        && (await git.RunAsync(repo, ["diff", "--quiet", commit, "HEAD"], ct).ConfigureAwait(false)).Success;
}
