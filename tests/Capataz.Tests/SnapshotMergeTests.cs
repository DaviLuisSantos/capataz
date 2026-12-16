using Capataz.Core.Api;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>
/// A job that started from the user's uncommitted changes: merging it brings only what the worker did, and the
/// user's changes stay in the folder, uncommitted, and out of the history.
/// </summary>
public class SnapshotMergeTests
{
    private const string Original = "one\ntwo\nthree\nfour\nfive\nsix\nseven\neight\nnine\n";

    private static readonly string[] Identity =
        ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false"];

    private static async Task<string> GitAsync(string dir, params string[] args) =>
        await new GitClient().RunCheckedAsync(dir, [.. Identity, .. args]);

    private static string Read(TempGitRepo repo, string file) =>
        File.ReadAllText(Path.Combine(repo.Path, file)).ReplaceLineEndings("\n");

    private static void Write(TempGitRepo repo, string file, string text) =>
        File.WriteAllText(Path.Combine(repo.Path, file), text);

    private static async Task<string> ShowAsync(TempGitRepo repo, string spec) =>
        (await GitAsync(repo.Path, "show", spec)).ReplaceLineEndings("\n");

    private static async Task<TempGitRepo> RepoAsync()
    {
        var repo = await TempGitRepo.CreateAsync();
        await GitAsync(repo.Path, "config", "core.autocrlf", "false");
        Write(repo, "code.txt", Original);
        await GitAsync(repo.Path, "add", "-A");
        await GitAsync(repo.Path, "commit", "-q", "-m", "code");
        // The user's work in progress: an edited tracked file and a new one.
        Write(repo, "code.txt", Original.Replace("one", "ONE mine"));
        Write(repo, "notes.md", "my notes\n");
        return repo;
    }

    /// <summary>A branch with one commit on top of <paramref name="from"/>, as a worker leaves it.</summary>
    private static async Task WorkerAsync(TempGitRepo repo, string branch, string from, Action<string> work)
    {
        var path = Path.Combine(Path.GetTempPath(), $"capataz-test-worker-{Guid.NewGuid():N}");
        await GitAsync(repo.Path, "worktree", "add", "-q", "-b", branch, path, from);
        try
        {
            work(path);
            await GitAsync(path, "add", "-A");
            await GitAsync(path, "commit", "-q", "-m", $"work on {branch}");
        }
        finally
        {
            await GitAsync(repo.Path, "worktree", "remove", "--force", path);
        }
    }

    private static Action<string> Edit(string file, string from, string to) => dir =>
    {
        var full = Path.Combine(dir, file);
        File.WriteAllText(full, File.ReadAllText(full).Replace(from, to));
    };

    private static Action<string> Add(string file, string text) => dir => File.WriteAllText(Path.Combine(dir, file), text);

    private static Task<MergeResponse> MergeAsync(TempGitRepo repo, string branch, string job, string? testedBase = null) =>
        new BranchMerger(new GitClient()).MergeAsync(repo.Path, branch, job, CancellationToken.None, testedBase);

    private static Task<string> SnapshotAsync(TempGitRepo repo) =>
        WorkingSnapshot.CreateAsync(new GitClient(), repo.Path, CancellationToken.None);

    [Fact]
    public async Task Only_the_work_of_the_worker_is_committed_and_the_users_changes_stay_uncommitted()
    {
        using var repo = await RepoAsync();
        var head = (await GitAsync(repo.Path, "rev-parse", "HEAD")).Trim();
        var snapshot = await SnapshotAsync(repo);
        await WorkerAsync(repo, "job1", snapshot, Add("worker.txt", "done\n"));

        var result = await MergeAsync(repo, "job1", "j1");

        Assert.Equal(MergeStatuses.Merged, result.Status);
        Assert.Equal(result.Commit, (await GitAsync(repo.Path, "rev-parse", "HEAD")).Trim());
        Assert.Equal(head, (await GitAsync(repo.Path, "rev-parse", "HEAD^")).Trim());
        Assert.Equal("worker.txt", (await GitAsync(repo.Path, "diff", "--name-only", head, "HEAD")).Trim());
        Assert.False((await new GitClient().RunAsync(repo.Path, ["merge-base", "--is-ancestor", snapshot, "HEAD"])).Success);
        Assert.Equal("done\n", Read(repo, "worker.txt"));
        Assert.Equal(Original.Replace("one", "ONE mine"), Read(repo, "code.txt"));
        Assert.Equal("my notes\n", Read(repo, "notes.md"));
        Assert.Equal(" M code.txt\n?? notes.md\n", (await GitAsync(repo.Path, "status", "--porcelain")).ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task A_file_edited_by_both_in_different_places_gets_both_and_only_the_workers_part_is_committed()
    {
        using var repo = await RepoAsync();
        var snapshot = await SnapshotAsync(repo);
        await WorkerAsync(repo, "job1", snapshot, Edit("code.txt", "nine", "NINE worker"));

        var result = await MergeAsync(repo, "job1", "j1");

        Assert.Equal(MergeStatuses.Merged, result.Status);
        Assert.Equal(Original.Replace("nine", "NINE worker"), await ShowAsync(repo, "HEAD:code.txt"));
        Assert.Equal(Original.Replace("one", "ONE mine").Replace("nine", "NINE worker"), Read(repo, "code.txt"));
    }

    [Fact]
    public async Task What_the_user_edited_after_the_job_started_is_kept()
    {
        using var repo = await RepoAsync();
        var snapshot = await SnapshotAsync(repo);
        await WorkerAsync(repo, "job1", snapshot, Edit("code.txt", "nine", "NINE worker"));
        Write(repo, "code.txt", Read(repo, "code.txt").Replace("five", "FIVE later"));

        var result = await MergeAsync(repo, "job1", "j1");

        Assert.Equal(MergeStatuses.Merged, result.Status);
        Assert.Equal(Original.Replace("one", "ONE mine").Replace("five", "FIVE later").Replace("nine", "NINE worker"), Read(repo, "code.txt"));
    }

    [Fact]
    public async Task Work_on_top_of_the_uncommitted_lines_is_a_conflict_and_touches_nothing()
    {
        using var repo = await RepoAsync();
        var head = (await GitAsync(repo.Path, "rev-parse", "HEAD")).Trim();
        var snapshot = await SnapshotAsync(repo);
        await WorkerAsync(repo, "job1", snapshot, Edit("code.txt", "ONE mine", "ONE mine, improved"));
        var status = await GitAsync(repo.Path, "status", "--porcelain");

        var result = await MergeAsync(repo, "job1", "j1");

        Assert.Equal(MergeStatuses.Conflict, result.Status);
        Assert.Contains("code.txt", result.Message);
        Assert.Equal(head, (await GitAsync(repo.Path, "rev-parse", "HEAD")).Trim());
        Assert.Equal(status, await GitAsync(repo.Path, "status", "--porcelain"));
        Assert.Equal(Original.Replace("one", "ONE mine"), Read(repo, "code.txt"));
    }

    [Fact]
    public async Task The_same_work_merges_once_the_user_committed_their_changes()
    {
        using var repo = await RepoAsync();
        var snapshot = await SnapshotAsync(repo);
        await WorkerAsync(repo, "job1", snapshot, Edit("code.txt", "ONE mine", "ONE mine, improved"));
        await GitAsync(repo.Path, "add", "-A");
        await GitAsync(repo.Path, "commit", "-q", "-m", "mine");

        var result = await MergeAsync(repo, "job1", "j1");

        Assert.Equal(MergeStatuses.Merged, result.Status);
        Assert.Equal(Original.Replace("one", "ONE mine, improved"), Read(repo, "code.txt"));
        Assert.Equal("", (await GitAsync(repo.Path, "status", "--porcelain")).Trim());
    }

    [Fact]
    public async Task Merging_the_same_job_twice_commits_once()
    {
        using var repo = await RepoAsync();
        var snapshot = await SnapshotAsync(repo);
        await WorkerAsync(repo, "job1", snapshot, Add("worker.txt", "done\n"));

        var first = await MergeAsync(repo, "job1", "j1");
        var second = await MergeAsync(repo, "job1", "j1");

        Assert.Equal(MergeStatuses.Merged, second.Status);
        Assert.Equal(first.Commit, second.Commit);
        Assert.Equal(first.Commit, (await GitAsync(repo.Path, "rev-parse", "HEAD")).Trim());
    }

    [Fact]
    public async Task A_continuation_of_a_merged_job_brings_only_what_it_added()
    {
        using var repo = await RepoAsync();
        var snapshot = await SnapshotAsync(repo);
        await WorkerAsync(repo, "job1", snapshot, Edit("code.txt", "nine", "NINE worker"));
        var first = await MergeAsync(repo, "job1", "j1");
        Assert.Equal(MergeStatuses.Merged, first.Status);
        // The second job reworks a line of the first: only the first job's tip is a correct base for it.
        await WorkerAsync(repo, "job2", "job1", Edit("code.txt", "NINE worker", "NINE again"));

        var second = await MergeAsync(repo, "job2", "j2");

        Assert.Equal(MergeStatuses.Merged, second.Status);
        Assert.Equal(Original.Replace("nine", "NINE again"), await ShowAsync(repo, "HEAD:code.txt"));
        Assert.Equal(Original.Replace("one", "ONE mine").Replace("nine", "NINE again"), Read(repo, "code.txt"));
    }

    [Fact]
    public async Task What_the_user_had_staged_stays_staged_and_out_of_the_commit()
    {
        using var repo = await RepoAsync();
        var snapshot = await SnapshotAsync(repo);
        await WorkerAsync(repo, "job1", snapshot, Add("worker.txt", "done\n"));
        await GitAsync(repo.Path, "add", "code.txt");

        var result = await MergeAsync(repo, "job1", "j1");

        Assert.Equal(MergeStatuses.Merged, result.Status);
        Assert.Equal(Original, await ShowAsync(repo, "HEAD:code.txt"));
        Assert.Equal("M  code.txt\n?? notes.md\n", (await GitAsync(repo.Path, "status", "--porcelain")).ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task It_is_never_merged_automatically()
    {
        using var repo = await RepoAsync();
        var head = (await GitAsync(repo.Path, "rev-parse", "HEAD")).Trim();
        var snapshot = await SnapshotAsync(repo);
        await WorkerAsync(repo, "job1", snapshot, Add("worker.txt", "done\n"));

        var result = await MergeAsync(repo, "job1", "j1", testedBase: snapshot);

        Assert.Equal(MergeStatuses.Skipped, result.Status);
        Assert.Equal(head, (await GitAsync(repo.Path, "rev-parse", "HEAD")).Trim());
    }
}
