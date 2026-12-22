using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>A portable stand-in for "npm install --package-lock-only": copies deps.txt over deps.lock.</summary>
public static class TestDependencySync
{
    public static DependencySyncOptions Options { get; } = new()
    {
        Rules =
        [
            new DependencySyncRule
            {
                Manifest = "deps.txt",
                Lockfile = "deps.lock",
                Command = OperatingSystem.IsWindows() ? "copy /y deps.txt deps.lock >nul" : "cp deps.txt deps.lock",
            },
        ],
    };
}

public class DependencySyncTests
{
    [Fact]
    public void Plan_runs_a_rule_only_where_the_manifest_changed_and_its_lockfile_exists()
    {
        using var dir = new TempDir("capataz-deps");
        Directory.CreateDirectory(Path.Combine(dir.Path, "web"));
        Directory.CreateDirectory(Path.Combine(dir.Path, "tools"));
        File.WriteAllText(Path.Combine(dir.Path, "web", "package-lock.json"), "{}");
        var sync = new DependencySync(new DependencySyncOptions(), new WorktreeManager(new GitClient(), Build.Reaper()));

        var plan = sync.Plan(dir.Path, ["web/package.json", "web/src/a.ts", "tools/package.json", @"web\package.json"]);

        var (folder, command) = Assert.Single(plan);
        Assert.Equal("web", folder);
        Assert.StartsWith("npm install --package-lock-only", command);
        Assert.Empty(new DependencySync(new DependencySyncOptions { Enabled = false }, new WorktreeManager(new GitClient(), Build.Reaper()))
            .Plan(dir.Path, ["web/package.json"]));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Changed_manifest_gets_its_lockfile_regenerated_and_committed_before_verification()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "deps.lock"), "old\n");
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "deps.lock"]);
        await repo.Git.RunCheckedAsync(repo.Path, ["-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "lockfile"]);
        var head = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();

        await using var h = await CoreHarness.CreateAsync(2, new FakeWorkerOptions { Name = "fake-deps", FileName = "deps.txt", Content = "new-dependency\n" });
        var (jobId, job) = await h.CreateJobAsync(repo);
        job = job with { BaseCommit = head };
        var plan = new Plan([new Subtask("A", "Add a dependency", "Add it", ["deps.txt"], [], "done", "fake-deps")]);

        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);
        Assert.True(result.Succeeded, result.FailureReason);

        var events = await h.SubtaskEventsAsync(jobId, "A");
        var synced = Assert.Single(events, e => e.Type == EventTypes.DependenciesSynced).GetPayload<DependenciesSynced>();
        Assert.True(synced.Succeeded);
        Assert.Equal("", synced.Directory);
        var committed = events.Single(e => e.Type == EventTypes.ChangesCommitted).GetPayload<ChangesCommitted>();
        Assert.Contains("deps.txt", committed.Files);
        Assert.Contains("deps.lock", committed.Files);

        var branch = JobScheduler.BranchName(jobId, "A");
        Assert.Equal(committed.Commit, await h.Worktrees.ResolveCommitAsync(repo.Path, branch));
        var lockOnBranch = await repo.Git.RunCheckedAsync(repo.Path, ["show", $"{branch}:deps.lock"]);
        Assert.Equal("new-dependency", lockOnBranch.Trim());
    }
}
