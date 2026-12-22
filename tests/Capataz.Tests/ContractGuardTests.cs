using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Processes;
using Capataz.Core.Tasks;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capataz.Tests;

/// <summary>The contract guard: only the subtask that owns the contract files may change them.</summary>
public class ContractGuardTests
{
    private static readonly string[] Globs = ["DESIGN.md", "timeline.json", "**/*.motion.json"];

    private static readonly string[] Identity =
        ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false"];

    private sealed class EditWorker(Func<string, Task> edit) : IWorker
    {
        public string Name => "editor";

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            await edit(workingDirectory);
            return new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), "Done.", false, false, TimeSpan.Zero, 0.01m);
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
        TempGitRepo repo, string baseCommit, bool owner, Func<string, Task> edit)
    {
        await using var harness = await CoreHarness.CreateAsync();
        var worker = new EditWorker(edit);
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
}
