using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Tasks;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>The contract guard: only the subtask that owns the contract files may change them.</summary>
public class ContractGuardTests
{
    private static readonly string[] Globs = ["DESIGN.md", "timeline.json", "**/*.motion.json"];

    private static readonly string[] Identity =
        ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false"];

    private sealed class EditWorker(Func<string, Task> edit, bool timesOut = false) : IWorker
    {
        public string Name => "editor";

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            await edit(workingDirectory);
            return new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), "Done.", timesOut, false, TimeSpan.Zero, 0.01m);
        }
    }

    private static async Task<(TempGitRepo Repo, string Commit)> RepoWithContractAsync()
    {
        var repo = await TempGitRepo.CreateAsync();
        Directory.CreateDirectory(Path.Combine(repo.Path, "scenes"));
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "timeline.json"), "base-timeline\n");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "scenes", "a.motion.json"), "base-assertions\n");
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        await repo.Git.RunCheckedAsync(repo.Path, [.. Identity, "commit", "-q", "-m", "add contract"]);
        return (repo, (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim());
    }

    private static async Task<(TaskState State, IReadOnlyList<TaskEvent> Events)> RunAsync(
        TempGitRepo repo, string baseCommit, bool owner, Func<string, Task> edit, bool timesOut = false)
    {
        await using var harness = await CoreHarness.CreateAsync();
        var worker = new EditWorker(edit, timesOut);
        var orchestrator = Build.TaskOrchestrator(
            harness.Store, harness.Hub, new WorkerRegistry([worker]), harness.Worktrees, new Verifier(harness.Worktrees),
            harness.Paths, TimeProvider.System, NullLogger<TaskOrchestrator>.Instance);

        var taskId = Guid.CreateVersion7().ToString("N");
        await harness.Store.AppendAsync(taskId, EventTypes.TaskCreated, new TaskCreated(
            repo.Path, "Change things", worker.Name, null, 120, "HEAD", baseCommit, ContractFiles: Globs, ContractOwner: owner));
        await orchestrator.RunAsync(taskId, CancellationToken.None, CancellationToken.None);

        var events = await harness.Store.ReadAsync(taskId);
        return (TaskProjection.Fold(events)!, events);
    }

    private static async Task<string> ShowAsync(TempGitRepo repo, string commit, string path) =>
        (await repo.Git.RunCheckedAsync(repo.Path, ["show", $"{commit}:{path}"])).Trim();

    [Fact]
    public void A_renamed_contract_file_counts_as_deleted()
    {
        var report = ContractGuard.Analyze(
            "R100\ttimeline.json\told/timeline.txt\nM\tscenes/a.txt\n", p => ContractPlan.Matches(p, Globs));

        Assert.Equal(["timeline.json"], report.Deleted);
        Assert.Empty(report.Modified);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_scene_that_edits_the_timeline_has_it_restored_in_its_commit()
    {
        var (repo, baseCommit) = await RepoWithContractAsync();
        using var cleanup = repo;

        var (state, events) = await RunAsync(repo, baseCommit, owner: false, async wd =>
        {
            await File.WriteAllTextAsync(Path.Combine(wd, "timeline.json"), "edited\n");
            await File.WriteAllTextAsync(Path.Combine(wd, "scenes", "extra.motion.json"), "new\n");
            await File.WriteAllTextAsync(Path.Combine(wd, "scenes", "a.txt"), "scene\n");
        });

        Assert.Equal(CapatazTaskStatus.Approved, state.Status);
        var guarded = Assert.Single(events, e => e.Type == EventTypes.ContractGuarded).GetPayload<ContractGuarded>();
        Assert.Equal(["scenes/extra.motion.json", "timeline.json"], guarded.Restored);
        Assert.Equal(["scenes/a.txt"], state.Changes!.Files);
        Assert.Equal("base-timeline", await ShowAsync(repo, state.Changes.Commit, "timeline.json"));
        var tree = await repo.Git.RunCheckedAsync(repo.Path, ["ls-tree", "-r", "--name-only", state.Changes.Commit]);
        Assert.DoesNotContain("extra.motion.json", tree);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_scene_that_deletes_an_assertion_file_fails()
    {
        var (repo, baseCommit) = await RepoWithContractAsync();
        using var cleanup = repo;

        var (state, _) = await RunAsync(repo, baseCommit, owner: false, wd =>
        {
            File.Delete(Path.Combine(wd, "scenes", "a.motion.json"));
            return Task.CompletedTask;
        });

        Assert.Equal(CapatazTaskStatus.Failed, state.Status);
        Assert.Equal("contract tamper: deleted scenes/a.motion.json", state.Reason);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_contract_subtask_may_write_the_contract()
    {
        var (repo, baseCommit) = await RepoWithContractAsync();
        using var cleanup = repo;

        var (state, events) = await RunAsync(repo, baseCommit, owner: true,
            wd => File.WriteAllTextAsync(Path.Combine(wd, "timeline.json"), "edited\n"));

        Assert.Equal(CapatazTaskStatus.Approved, state.Status);
        Assert.DoesNotContain(events, e => e.Type == EventTypes.ContractGuarded);
        Assert.Equal("edited", await ShowAsync(repo, state.Changes!.Commit, "timeline.json"));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_partial_commit_of_a_worker_out_of_time_has_the_contract_back()
    {
        var (repo, baseCommit) = await RepoWithContractAsync();
        using var cleanup = repo;

        var (state, events) = await RunAsync(repo, baseCommit, owner: false, async wd =>
        {
            File.Delete(Path.Combine(wd, "scenes", "a.motion.json"));
            await File.WriteAllTextAsync(Path.Combine(wd, "timeline.json"), "edited\n");
            await File.WriteAllTextAsync(Path.Combine(wd, "scenes", "a.txt"), "half a scene\n");
        }, timesOut: true);

        Assert.StartsWith(WorkerFailures.MaxSteps, state.Reason);
        Assert.Equal(["scenes/a.txt"], state.Changes!.Files);
        Assert.Equal("base-timeline", await ShowAsync(repo, state.Changes.Commit, "timeline.json"));
        Assert.Equal("base-assertions", await ShowAsync(repo, state.Changes.Commit, "scenes/a.motion.json"));
        Assert.Contains(events, e => e.Type == EventTypes.ContractGuarded);
    }

    [Fact]
    public async Task A_repair_may_edit_the_contract_but_not_drop_it()
    {
        const string assertions = """{"assertions":[{"kind":"staysInFrame","selector":"#a"}]}""";
        var before = new Dictionary<string, string>
        {
            ["timeline.json"] = "{}", ["DESIGN.md"] = "# Design", ["a.motion.json"] = assertions, ["b.motion.json"] = assertions,
        };
        var after = new Dictionary<string, string>
        {
            ["timeline.json"] = """{"fps":30}""", ["DESIGN.md"] = "\n", ["a.motion.json"] = """{"assertions":[]}""",
            ["b.motion.json"] = assertions.Replace("#a", "#b"), ["new.motion.json"] = """{"assertions":[]}""",
        };

        var undue = await ContractGuard.UndueInRepairAsync(
            new ContractGuardReport([.. after.Keys], ["gone.motion.json"]),
            path => Task.FromResult(before.GetValueOrDefault(path)), path => Task.FromResult(after.GetValueOrDefault(path)));

        Assert.Equal(["gone.motion.json", "DESIGN.md", "a.motion.json"], undue);
    }

    [Fact]
    public void A_conflict_may_not_be_resolved_by_emptying_the_contract_unless_one_side_had_done_it()
    {
        const string assertions = """{"assertions":[{"kind":"staysInFrame"}]}""";
        const string none = """{"assertions":[]}""";

        Assert.True(ContractGuard.EmptiedInConflict([assertions, assertions], none));
        Assert.True(ContractGuard.EmptiedInConflict([assertions, null], ""));
        Assert.False(ContractGuard.EmptiedInConflict([assertions, none], none));
        Assert.False(ContractGuard.EmptiedInConflict([assertions, assertions], assertions));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_conflict_in_the_contract_resolved_by_emptying_it_is_refused()
    {
        var (repo, baseCommit) = await RepoWithContractAsync();
        using var cleanup = repo;
        await using var harness = await CoreHarness.CreateAsync();
        foreach (var branch in new[] { "capataz/integration", "capataz/other" })
        {
            var path = Path.Combine(harness.Paths.WorktreesDirectory, "seed");
            await harness.Worktrees.CreateBranchWorktreeAsync(repo.Path, path, branch, baseCommit);
            await File.WriteAllTextAsync(Path.Combine(path, "timeline.json"), branch + "\n");
            await harness.Worktrees.CommitAllAsync(path, "change");
            await harness.Worktrees.RemoveWorktreeAsync(repo.Path, path);
        }

        var tip = await harness.Worktrees.ResolveCommitAsync(repo.Path, "capataz/integration");

        using var calls = new FreeCallScope(harness.Paths.Root, Guid.NewGuid().ToString("N"), new FreeCallOptions { Enabled = true }, TimeProvider.System, _ => { });
        using var context = calls.Enter();
        string? role = null;
        // The worker concludes the merge itself: refused, its commit must not stay on the branch.
        var outcome = await RepairAsync(harness, repo, RepairKind.IntegrationConflict, "capataz/other", async wd =>
        {
            role = FreeCallScope.Current?.Role;
            await File.WriteAllTextAsync(Path.Combine(wd, "timeline.json"), "\n");
            await harness.Worktrees.CommitMergeAsync(wd, "mine");
        });

        Assert.Equal(FreeCallRoles.Repair, role);
        Assert.False(outcome.Succeeded);
        Assert.Equal(["contract tamper: emptied timeline.json"], outcome.LastOutput);
        Assert.Equal(tip, await harness.Worktrees.ResolveCommitAsync(repo.Path, "capataz/integration"));
        Assert.Equal("capataz/integration", await ShowAsync(repo, "capataz/integration", "timeline.json"));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_repair_of_the_integration_keeps_its_edit_and_gets_the_deleted_file_back()
    {
        var (repo, baseCommit) = await RepoWithContractAsync();
        using var cleanup = repo;
        await using var harness = await CoreHarness.CreateAsync();
        await harness.Worktrees.CreateBranchAsync(repo.Path, "capataz/integration", baseCommit);

        var outcome = await RepairAsync(harness, repo, RepairKind.CheckFindings, null, async wd =>
        {
            File.Delete(Path.Combine(wd, "scenes", "a.motion.json"));
            await File.WriteAllTextAsync(Path.Combine(wd, "timeline.json"), "corrected\n");
        });

        Assert.True(outcome.Succeeded);
        Assert.Equal(outcome.Commit, await harness.Worktrees.ResolveCommitAsync(repo.Path, "capataz/integration"));
        Assert.Equal("corrected", await ShowAsync(repo, outcome.Commit!, "timeline.json"));
        Assert.Equal("base-assertions", await ShowAsync(repo, outcome.Commit!, "scenes/a.motion.json"));
        var guarded = Assert.Single(await harness.Store.ReadJobAsync("job"), e => e.Type == EventTypes.ContractGuarded);
        Assert.Equal(["scenes/a.motion.json"], guarded.GetPayload<ContractGuarded>().Restored);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_repair_of_a_conflict_leaves_the_contract_as_merged()
    {
        var (repo, baseCommit) = await RepoWithContractAsync();
        using var cleanup = repo;
        await using var harness = await CoreHarness.CreateAsync();
        // The other side also changes the timeline, with no conflict there: the merged version is the one to keep.
        foreach (var (branch, timeline) in new[] { ("capataz/integration", "base-timeline\n"), ("capataz/other", "new-timeline\n") })
        {
            var path = Path.Combine(harness.Paths.WorktreesDirectory, "seed");
            await harness.Worktrees.CreateBranchWorktreeAsync(repo.Path, path, branch, baseCommit);
            await File.WriteAllTextAsync(Path.Combine(path, "same.txt"), branch + "\n");
            await File.WriteAllTextAsync(Path.Combine(path, "timeline.json"), timeline);
            await harness.Worktrees.CommitAllAsync(path, "change");
            await harness.Worktrees.RemoveWorktreeAsync(repo.Path, path);
        }

        var outcome = await RepairAsync(harness, repo, RepairKind.IntegrationConflict, "capataz/other", async wd =>
        {
            await File.WriteAllTextAsync(Path.Combine(wd, "same.txt"), "both\n");
            await File.WriteAllTextAsync(Path.Combine(wd, "timeline.json"), "edited\n");
            // Staged, the changes are the index: only what the merge gave can tell them.
            await repo.Git.RunCheckedAsync(wd, ["rm", "-q", "scenes/a.motion.json"]);
            await repo.Git.RunCheckedAsync(wd, ["add", "-A"]);
        });

        Assert.True(outcome.Succeeded);
        Assert.Equal("both", await ShowAsync(repo, outcome.Commit!, "same.txt"));
        Assert.Equal("new-timeline", await ShowAsync(repo, outcome.Commit!, "timeline.json"));
        Assert.Equal("base-assertions", await ShowAsync(repo, outcome.Commit!, "scenes/a.motion.json"));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_repair_worker_that_commits_by_itself_does_not_escape_the_guard()
    {
        var (repo, baseCommit) = await RepoWithContractAsync();
        using var cleanup = repo;
        await using var harness = await CoreHarness.CreateAsync();
        await harness.Worktrees.CreateBranchAsync(repo.Path, "capataz/integration", baseCommit);

        var outcome = await RepairAsync(harness, repo, RepairKind.CheckFindings, null, async wd =>
        {
            File.Delete(Path.Combine(wd, "scenes", "a.motion.json"));
            await harness.Worktrees.CommitAllAsync(wd, "mine");
        });

        Assert.False(outcome.Succeeded);
        Assert.Contains("contract tamper", Assert.Single(outcome.LastOutput));
        Assert.Equal(baseCommit, await harness.Worktrees.ResolveCommitAsync(repo.Path, "capataz/integration"));
        Assert.Equal("base-assertions", await ShowAsync(repo, "capataz/integration", "scenes/a.motion.json"));

        // What it did besides the contract counts as its repair.
        outcome = await RepairAsync(harness, repo, RepairKind.CheckFindings, null, async wd =>
        {
            File.Delete(Path.Combine(wd, "scenes", "a.motion.json"));
            await File.WriteAllTextAsync(Path.Combine(wd, "scenes", "a.txt"), "fixed\n");
            await harness.Worktrees.CommitAllAsync(wd, "mine");
        });

        Assert.True(outcome.Succeeded);
        Assert.Equal(outcome.Commit, await harness.Worktrees.ResolveCommitAsync(repo.Path, "capataz/integration"));
        Assert.Equal("fixed", await ShowAsync(repo, "capataz/integration", "scenes/a.txt"));
        Assert.Equal("base-assertions", await ShowAsync(repo, "capataz/integration", "scenes/a.motion.json"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Slow")]
    public async Task A_merge_without_conflicts_that_the_repair_worker_commits_itself_is_its_repair(bool merges)
    {
        var (repo, baseCommit) = await RepoWithContractAsync();
        using var cleanup = repo;
        await using var harness = await CoreHarness.CreateAsync();
        foreach (var branch in new[] { "integration", "other" })
        {
            var path = Path.Combine(harness.Paths.WorktreesDirectory, "seed");
            await harness.Worktrees.CreateBranchWorktreeAsync(repo.Path, path, "capataz/" + branch, baseCommit);
            await File.WriteAllTextAsync(Path.Combine(path, branch + ".txt"), branch + "\n");
            await harness.Worktrees.CommitAllAsync(path, "change");
            await harness.Worktrees.RemoveWorktreeAsync(repo.Path, path);
        }
        var tip = await harness.Worktrees.ResolveCommitAsync(repo.Path, "capataz/integration");

        var outcome = await RepairAsync(harness, repo, RepairKind.IntegrationConflict, "capataz/other", async wd =>
        {
            // A commit that dropped the merge does not have the work of the other branch.
            if (!merges)
                await repo.Git.RunCheckedAsync(wd, ["merge", "--abort"]);
            File.Delete(Path.Combine(wd, "scenes", "a.motion.json"));
            await File.WriteAllTextAsync(Path.Combine(wd, "scenes", "a.txt"), "adjusted\n");
            await harness.Worktrees.CommitMergeAsync(wd, "mine");
        });

        Assert.Equal(merges, outcome.Succeeded);
        Assert.Equal(merges ? outcome.Commit : tip, await harness.Worktrees.ResolveCommitAsync(repo.Path, "capataz/integration"));
        if (!merges)
            return;
        Assert.Equal("other", await ShowAsync(repo, outcome.Commit!, "other.txt"));
        Assert.Equal("adjusted", await ShowAsync(repo, outcome.Commit!, "scenes/a.txt"));
        Assert.Equal("base-assertions", await ShowAsync(repo, outcome.Commit!, "scenes/a.motion.json"));
        Assert.True(await harness.Worktrees.IsAncestorAsync(repo.Path, "capataz/other", outcome.Commit!));
    }

    private static async Task<RepairOutcome> RepairAsync(
        CoreHarness harness, TempGitRepo repo, RepairKind kind, string? mergeBranch, Func<string, Task> edit)
    {
        await harness.Store.AppendAsync("job", JobEventTypes.JobCreated, new JobCreated(
            repo.Path, "Make a video", null, null, ["editor"], "HEAD", repo.InitialCommit, false, Kind: "motion"), new EventScope("job", null));
        var worker = new EditWorker(edit);
        var engine = Build.RepairEngine(new WorkerRegistry([worker]), worker, harness.Worktrees, new Verifier(harness.Worktrees),
            harness.Store, harness.Paths, Options.Create(new CapatazOptions()));
        return await engine.RepairAsync(
            new RepairRequest("job", null, kind, repo.Path, "capataz/integration", "Make a video", "editor", "", [], ["finding"], [], mergeBranch),
            null, CancellationToken.None);
    }
}
