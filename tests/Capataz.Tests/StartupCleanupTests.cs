using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capataz.Tests;

/// <summary>Startup cleanup of worktrees whose directory is gone and of the git push idempotency.</summary>
public sealed class StartupCleanupTests : IAsyncLifetime
{
    private TempGitRepo _repo = null!;

    public async Task InitializeAsync() => _repo = await TempGitRepo.CreateAsync();

    public Task DisposeAsync()
    {
        _repo.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_locked_worktree_whose_directory_was_deleted_is_gone_after_cleanup()
    {
        var worktrees = new WorktreeManager(_repo.Git, Build.Reaper());
        var path = Path.Combine(Path.GetTempPath(), "capataz-stale-" + Guid.NewGuid().ToString("N")[..8]);
        await worktrees.CreateBranchWorktreeAsync(_repo.Path, path, "capataz/stale", _repo.InitialCommit);
        await _repo.Git.RunCheckedAsync(_repo.Path, ["worktree", "lock", path]);
        Directory.Delete(path, recursive: true);

        var unlocked = await worktrees.RemoveStaleLocksAsync(_repo.Path);

        Assert.Equal(1, unlocked);
        var list = await _repo.Git.RunCheckedAsync(_repo.Path, ["worktree", "list", "--porcelain"]);
        Assert.DoesNotContain("capataz-stale-", list);
    }

    [Fact]
    public async Task Cleanup_with_nothing_stale_changes_nothing()
    {
        var worktrees = new WorktreeManager(_repo.Git, Build.Reaper());

        Assert.Equal(0, await worktrees.RemoveStaleLocksAsync(_repo.Path));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_repeated_push_request_does_not_push_twice()
    {
        using var remote = new TempDir("capataz-bare");
        var git = _repo.Git;
        await git.RunCheckedAsync(remote.Path, ["init", "-q", "--bare", "-b", "main"]);
        await git.RunCheckedAsync(_repo.Path, ["remote", "add", "origin", remote.Path]);
        await git.RunCheckedAsync(_repo.Path, ["push", "-q", "-u", "origin", "main"]);

        // Counts the pushes the remote receives.
        var counter = Path.Combine(remote.Path, "pushes.log").Replace('\\', '/');
        var hook = Path.Combine(remote.Path, "hooks", "pre-receive");
        Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        await File.WriteAllTextAsync(hook, $"#!/bin/sh\necho push >> \"{counter}\"\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        await File.WriteAllTextAsync(Path.Combine(_repo.Path, "local.txt"), "local");
        await git.RunCheckedAsync(_repo.Path, ["add", "-A"]);
        await git.RunCheckedAsync(_repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "local"]);

        // No verification command: the verifier and the data paths are never touched.
        var syncer = new GitSyncer(new WorktreeManager(git, Build.Reaper()), null!, null!, NullLogger<GitSyncer>.Instance);
        var request = new GitSyncRequest(GitSyncRequest.Push, null);

        var first = await syncer.RunAsync("job-1", _repo.Path, request, null, CancellationToken.None);
        var second = await syncer.RunAsync("job-2", _repo.Path, request, null, CancellationToken.None);

        Assert.Null(first.FailureReason);
        Assert.Null(second.FailureReason);
        Assert.Contains("Push feito", first.Report);
        Assert.DoesNotContain("Push feito", second.Report);
        Assert.Single(File.ReadAllLines(counter));
    }
}
