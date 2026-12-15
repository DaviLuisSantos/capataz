using Capataz.Cli;
using Capataz.Core.Git;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>The commits Capataz writes belong to the owner of the repository, not to the tool.</summary>
public class GitIdentityTests
{
    private const string Owner = "João Dono <dono@example.com>|João Dono <dono@example.com>";

    private static async Task<TempGitRepo> OwnedRepoAsync()
    {
        var repo = await TempGitRepo.CreateAsync();
        await repo.Git.RunCheckedAsync(repo.Path, ["config", "user.name", "João Dono"]);
        await repo.Git.RunCheckedAsync(repo.Path, ["config", "user.email", "dono@example.com"]);
        return repo;
    }

    private static async Task<string> SignersAsync(TempGitRepo repo, string commit) =>
        (await repo.Git.RunCheckedAsync(repo.Path, ["log", "-1", "--format=%an <%ae>|%cn <%ce>", commit])).Trim();

    [Fact]
    public async Task Subtask_commits_and_integration_merges_use_the_identity_of_the_repository()
    {
        using var repo = await OwnedRepoAsync();
        using var data = new TempDir();
        var wt = new WorktreeManager(repo.Git);
        var (a, b) = (Path.Combine(data.Path, "a"), Path.Combine(data.Path, "b"));
        await wt.CreateBranchWorktreeAsync(repo.Path, a, "job/a", repo.InitialCommit);
        await wt.CreateBranchWorktreeAsync(repo.Path, b, "job/b", repo.InitialCommit);
        await File.WriteAllTextAsync(Path.Combine(a, "a.txt"), "a");
        await File.WriteAllTextAsync(Path.Combine(b, "b.txt"), "b");

        var commit = await wt.CommitAllAsync(a, "capataz: a");
        await wt.CommitAllAsync(b, "capataz: b");
        var merged = await wt.MergeAsync(a, ["job/b"]);

        Assert.Equal(Owner, await SignersAsync(repo, commit!.Commit));
        Assert.True(merged.Succeeded);
        Assert.Equal(Owner, await SignersAsync(repo, "job/a"));
        Assert.Equal(Owner, await SignersAsync(repo, await wt.CommitMergeAsync(b, "concluded merge")));
    }

    [Fact]
    public async Task The_snapshot_of_uncommitted_work_uses_the_identity_of_the_repository()
    {
        using var repo = await OwnedRepoAsync();
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "wip.txt"), "wip");

        Assert.Equal(Owner, await SignersAsync(repo, await UncommittedSnapshot.CreateAsync(repo.Path, default)));
    }

    [Fact]
    public async Task Without_an_email_the_fallback_signs()
    {
        using var repo = await OwnedRepoAsync();
        await repo.Git.RunCheckedAsync(repo.Path, ["config", "user.email", ""]);

        Assert.Equal(GitIdentity.Fallback, await GitIdentity.ResolveAsync(repo.Git, repo.Path));
    }
}
