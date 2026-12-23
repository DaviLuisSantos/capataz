using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core;
using Capataz.Core.Verification;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class WorktreeMergeTests
{
    private static async Task<string> BranchWithFileAsync(WorktreeManager wt, TempGitRepo repo, TempDir data, string branch, string file, string content)
    {
        var path = Path.Combine(data.Path, branch.Replace('/', '_'));
        await wt.CreateBranchWorktreeAsync(repo.Path, path, branch, repo.InitialCommit);
        await File.WriteAllTextAsync(Path.Combine(path, file), content);
        await wt.CommitAllAsync(path, "change");
        await wt.RemoveWorktreeAsync(repo.Path, path);
        return branch;
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Clean_merge_is_committed_by_CommitMergeAsync()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-merge");
        var wt = new WorktreeManager(repo.Git, Build.Reaper());
        await BranchWithFileAsync(wt, repo, data, "capataz/a", "a.txt", "a\n");
        await BranchWithFileAsync(wt, repo, data, "capataz/integ-src", "b.txt", "b\n");

        var integ = Path.Combine(data.Path, "integ");
        await wt.CreateBranchWorktreeAsync(repo.Path, integ, "capataz/integ", repo.InitialCommit);
        Assert.Empty(await wt.StartMergeAsync(integ, "capataz/a"));
        var c1 = await wt.CommitMergeAsync(integ, "merge a");
        Assert.Empty(await wt.StartMergeAsync(integ, "capataz/integ-src"));
        var c2 = await wt.CommitMergeAsync(integ, "merge b");

        Assert.NotEqual(c1, c2);
        Assert.True(File.Exists(Path.Combine(integ, "a.txt")));
        Assert.True(File.Exists(Path.Combine(integ, "b.txt")));
        await wt.RemoveWorktreeAsync(repo.Path, integ);
        Assert.Equal(c2, await wt.ResolveCommitAsync(repo.Path, "capataz/integ"));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task An_ignored_output_written_during_a_merge_goes_in_its_commit()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-merge");
        var wt = new WorktreeManager(repo.Git, Build.Reaper());
        await BranchWithFileAsync(wt, repo, data, "capataz/a", ".gitignore", "out/\n");
        var integ = Path.Combine(data.Path, "integ");
        await wt.CreateBranchWorktreeAsync(repo.Path, integ, "capataz/job-1/integration", repo.InitialCommit);

        using (wt.CommitIgnored("capataz/job-1/", ["out/**/*.md"], []))
        {
            Assert.Empty(await wt.StartMergeAsync(integ, "capataz/a"));
            Directory.CreateDirectory(Path.Combine(integ, "out"));
            await File.WriteAllTextAsync(Path.Combine(integ, "out", "new.md"), "new\n");
            var commit = await wt.CommitMergeAsync(integ, "merge a");

            Assert.Contains("out/new.md", await wt.ListFilesAsync(repo.Path, commit));
        }
        await wt.RemoveWorktreeAsync(repo.Path, integ);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task What_the_setup_left_in_the_worktree_is_committed_only_once_it_changes()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-setup");
        var wt = new WorktreeManager(repo.Git, Build.Reaper());
        var path = Path.Combine(data.Path, "w");
        await wt.CreateBranchWorktreeAsync(repo.Path, path, "capataz/job-1/a", repo.InitialCommit);

        using (wt.CommitIgnored("capataz/job-1/", ["out/**/*.md"], []))
        {
            foreach (var name in new[] { "gerado.txt", "mudado.txt" })
                await File.WriteAllTextAsync(Path.Combine(path, name), "x\n");
            await wt.RecordIgnoredAsync(path);
            await File.WriteAllTextAsync(Path.Combine(path, "mudado.txt"), "outro\n");
            await File.WriteAllTextAsync(Path.Combine(path, "novo.txt"), "n\n");

            var commit = await wt.CommitAllAsync(path, "work");

            Assert.Equal(["mudado.txt", "novo.txt"], commit!.Files.Order(StringComparer.Ordinal));
            Assert.Equal(["gerado.txt"], wt.LeftBySetup("capataz/job-1/"));
        }
        await wt.RemoveWorktreeAsync(repo.Path, path);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_users_later_commits_are_told_apart_from_the_work_of_the_job()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-user-files");
        var wt = new WorktreeManager(repo.Git, Build.Reaper());
        var path = Path.Combine(data.Path, "w");
        await wt.CreateBranchWorktreeAsync(repo.Path, path, "capataz/job-1/integration", repo.InitialCommit);
        await File.WriteAllTextAsync(Path.Combine(path, "do-job.md"), "x\n");
        await wt.CommitAllAsync(path, "work");
        foreach (var name in new[] { "do-usuario.md", "mudado.md", "apagado.md" })
            await File.WriteAllTextAsync(Path.Combine(repo.Path, name), $"{name}\n");
        var user = (await wt.CommitAllAsync(repo.Path, "mine"))!.Commit;
        Assert.Empty(await wt.StartMergeAsync(path, user));
        await wt.CommitMergeAsync(path, "sync");
        await File.WriteAllTextAsync(Path.Combine(path, "mudado.md"), "do job\n");
        File.Delete(Path.Combine(path, "apagado.md"));
        var synced = (await wt.CommitAllAsync(path, "more work"))!.Commit;
        var job = new JobCreated(repo.Path, "Resuma", null, null, [], "HEAD", repo.InitialCommit, false, Kind: "general");

        var changes = await new VerifierStageRunner(new Verifier(wt), wt, new DataPaths(data.Path)).JobChangesAsync(job, synced, CancellationToken.None);

        Assert.Equal(["do-job.md", "mudado.md"], changes.Changed.Order(StringComparer.Ordinal));
        Assert.Equal(["apagado.md"], changes.Deleted);
        Assert.Contains("do-usuario.md", changes.Users);
        Assert.DoesNotContain("do-job.md", changes.Users);
        await wt.RemoveWorktreeAsync(repo.Path, path);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Conflict_is_left_in_place_and_can_be_resolved()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-merge");
        var wt = new WorktreeManager(repo.Git, Build.Reaper());
        await BranchWithFileAsync(wt, repo, data, "capataz/x", "same.txt", "x\n");
        await BranchWithFileAsync(wt, repo, data, "capataz/y", "same.txt", "y\n");

        var integ = Path.Combine(data.Path, "integ");
        await wt.CreateBranchWorktreeAsync(repo.Path, integ, "capataz/integ", repo.InitialCommit);
        Assert.Empty(await wt.StartMergeAsync(integ, "capataz/x"));
        await wt.CommitMergeAsync(integ, "merge x");

        var conflicts = await wt.StartMergeAsync(integ, "capataz/y");
        Assert.Equal(["same.txt"], conflicts);
        Assert.Contains("<<<<<<<", await File.ReadAllTextAsync(Path.Combine(integ, "same.txt")));

        await File.WriteAllTextAsync(Path.Combine(integ, "same.txt"), "resolved\n");
        var head = await wt.CommitMergeAsync(integ, "resolve");
        Assert.Equal(head, await wt.ResolveCommitAsync(integ, "HEAD"));
        await wt.RemoveWorktreeAsync(repo.Path, integ);
    }

    [Fact]
    public async Task Worktree_can_be_created_on_an_existing_branch()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-merge");
        var wt = new WorktreeManager(repo.Git, Build.Reaper());
        await BranchWithFileAsync(wt, repo, data, "capataz/a", "a.txt", "a\n");

        var path = Path.Combine(data.Path, "again");
        await wt.CreateWorktreeOnBranchAsync(repo.Path, path, "capataz/a");
        Assert.True(File.Exists(Path.Combine(path, "a.txt")));
        await wt.RemoveWorktreeAsync(repo.Path, path);
        Assert.True(await wt.BranchExistsAsync(repo.Path, "capataz/a"));
    }

    [Fact]
    public async Task ResetWorktree_keeps_testmondata_and_drops_other_untracked_files()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-merge");
        var wt = new WorktreeManager(repo.Git, Build.Reaper());
        var path = Path.Combine(data.Path, "pool");
        await wt.CreateDetachedWorktreeAsync(repo.Path, path, repo.InitialCommit);
        await File.WriteAllTextAsync(Path.Combine(path, ".testmondata"), "db");
        await File.WriteAllTextAsync(Path.Combine(path, "stray.txt"), "x");

        await wt.ResetWorktreeAsync(path, repo.InitialCommit);

        Assert.True(File.Exists(Path.Combine(path, ".testmondata")));
        Assert.False(File.Exists(Path.Combine(path, "stray.txt")));
        await wt.RemoveWorktreeAsync(repo.Path, path);
    }
}
