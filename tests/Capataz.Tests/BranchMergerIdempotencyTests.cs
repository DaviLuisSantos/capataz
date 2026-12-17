using Capataz.Core.Api;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>
/// A job merged once is not merged again: a crash between the merge and its event makes a resumed job rebuild its
/// integration branch (a new commit with the same files), and that branch must not land a second, empty merge.
/// </summary>
public class BranchMergerIdempotencyTests
{
    private static readonly string[] Identity = ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false"];

    /// <summary>A branch off the initial commit with <paramref name="file"/>; a new commit each call (its date differs).</summary>
    private static async Task<string> BranchWithAsync(TempGitRepo repo, string branch, string file, string content, int second, string? extra = null)
    {
        await repo.Git.RunCheckedAsync(repo.Path, ["branch", "-f", branch, repo.InitialCommit]);
        await repo.Git.RunCheckedAsync(repo.Path, ["checkout", "-q", branch]);
        await File.WriteAllTextAsync(Path.Combine(repo.Path, file), content);
        if (extra is not null)
            await File.WriteAllTextAsync(Path.Combine(repo.Path, extra), "more\n");
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        var date = $"2026-12-10T10:00:{second:00}Z";
        await repo.Git.RunCheckedAsync(repo.Path,
            [.. Identity, "-c", $"user.date={date}", "commit", "-q", "--date", date, "-m", "work"]);
        var commit = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
        await repo.Git.RunCheckedAsync(repo.Path, ["checkout", "-q", "main"]);
        return commit;
    }

    private static async Task<int> CommitCountAsync(TempGitRepo repo) =>
        int.Parse((await repo.Git.RunCheckedAsync(repo.Path, ["rev-list", "--count", "HEAD"])).Trim());

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_rebuilt_branch_with_the_same_files_is_not_merged_twice()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var merger = new BranchMerger(new GitClient());
        const string branch = "capataz/job-abc/integration";

        var first = await BranchWithAsync(repo, branch, "a.txt", "a\n", 1);
        var merged = await merger.MergeAsync(repo.Path, branch, "job-abc", CancellationToken.None);
        Assert.Equal(MergeStatuses.Merged, merged.Status);
        var count = await CommitCountAsync(repo);

        // The resume rebuilds the branch: another commit, the same files.
        var rebuilt = await BranchWithAsync(repo, branch, "a.txt", "a\n", 2);
        Assert.NotEqual(first, rebuilt);
        var again = await merger.MergeAsync(repo.Path, branch, "job-abc", CancellationToken.None);

        Assert.Equal(MergeStatuses.Merged, again.Status);
        Assert.Equal(merged.Commit, again.Commit);
        Assert.Contains("already merged", again.Message);
        Assert.Equal(count, await CommitCountAsync(repo));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_branch_with_other_files_or_of_another_job_is_merged()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var merger = new BranchMerger(new GitClient());
        const string branch = "capataz/job-abc/integration";

        await BranchWithAsync(repo, branch, "a.txt", "a\n", 1);
        var merged = await merger.MergeAsync(repo.Path, branch, "job-abc", CancellationToken.None);

        // Same job, different content (one more file): a real change, merged.
        await BranchWithAsync(repo, branch, "a.txt", "a\n", 2, extra: "c.txt");
        var changed = await merger.MergeAsync(repo.Path, branch, "job-abc", CancellationToken.None);
        Assert.Equal(MergeStatuses.Merged, changed.Status);
        Assert.NotEqual(merged.Commit, changed.Commit);

        // Another job's branch is never taken for this one's.
        const string other = "capataz/job-def/integration";
        await BranchWithAsync(repo, other, "b.txt", "b\n", 3);
        var otherJob = await merger.MergeAsync(repo.Path, other, "job-def", CancellationToken.None);
        Assert.Equal(MergeStatuses.Merged, otherJob.Status);
        Assert.NotEqual(changed.Commit, otherJob.Commit);
        Assert.Equal("b\n", (await File.ReadAllTextAsync(Path.Combine(repo.Path, "b.txt"))).Replace("\r\n", "\n"));
    }
}
