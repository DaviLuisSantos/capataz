using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Media;
using Capataz.Core.Processes;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>The contract step of the scheduler, with a real git repo, a fake runner and fake narration programs.</summary>
[Trait("Category", "Slow")]
public sealed class JobSchedulerContractTests : IDisposable
{
    private readonly TempDir _data = new("capataz-contract-scheduler");
    private readonly FakeNarrator _narrator = new();

    public void Dispose() => _data.Dispose();

    private static readonly Plan Video = new(
    [
        new Subtask("contract", "Contract", "Write the contract", ["timeline.json", "narration/script.md"], [], "done", "fake"),
        new Subtask("scene", "Scene", "Draw the scene", ["scene.html"], ["contract"], "done", "fake"),
    ]);

    [Fact]
    public async Task The_scenes_start_from_the_commit_that_holds_the_bound_timeline()
    {
        var (result, runner) = await RunAsync("motion");

        Assert.True(result.Succeeded, result.FailureReason);
        var timeline = TimelineFile.Parse(runner.TimelineSeenBy["scene"]);
        Assert.Equal([1.5, 0.5], timeline.Scenes.Select(s => s.Duration));
    }

    [Fact]
    public async Task A_failed_narration_fails_the_contract_and_skips_the_scenes()
    {
        _narrator.ExitCode = 1;

        var (result, runner) = await RunAsync("motion");

        Assert.False(result.Succeeded);
        Assert.StartsWith("subtask contract failed: narration: ", result.FailureReason);
        Assert.DoesNotContain("scene", runner.TimelineSeenBy.Keys);
    }

    [Fact]
    public async Task A_voice_the_machine_lacks_is_the_failure_kind_of_the_job()
    {
        (_narrator.ExitCode, _narrator.Python) = (1, 3);

        var (result, _) = await RunAsync("motion");

        Assert.Equal(JobRunner.VoiceMissing, result.FailureKind);
    }

    [Fact]
    public async Task A_code_job_runs_no_contract_step()
    {
        var (result, runner) = await RunAsync(kind: null);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Empty(_narrator.Commands);
        Assert.DoesNotContain("\"duration\"", runner.TimelineSeenBy["scene"]);
    }

    [Fact]
    public async Task A_resumed_job_binds_the_timeline_its_narration_left_as_a_draft()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { Kind = "motion" });
        var runner = new ContractRunner(repo, h.Worktrees, _data.Path);
        var scheduler = Build.JobScheduler(runner, h.Store, h.Repair, h.Guard, h.Policy, worktrees: h.Worktrees, paths: h.Paths,
            contract: Build.ContractPreparer(h.Worktrees, h.Store, h.Paths, _narrator));
        // The first run leaves the contract on its branch with the narration undone.
        _narrator.ExitCode = 1;
        await scheduler.RunAsync(jobId, Video, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);
        _narrator.ExitCode = 0;

        var result = await scheduler.RunAsync(jobId, Video, job, 60, CancellationToken.None, ["contract"]).WaitAsync(TestTimeouts.Flow);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal([1.5, 0.5], TimelineFile.Parse(runner.TimelineSeenBy["scene"]).Scenes.Select(s => s.Duration));
    }

    private async Task<(ScheduleResult Result, ContractRunner Runner)> RunAsync(string? kind)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { Kind = kind });
        var runner = new ContractRunner(repo, h.Worktrees, _data.Path);
        var scheduler = Build.JobScheduler(runner, h.Store, h.Repair, h.Guard, h.Policy, worktrees: h.Worktrees, paths: h.Paths,
            contract: Build.ContractPreparer(h.Worktrees, h.Store, h.Paths, _narrator));

        var result = await scheduler.RunAsync(jobId, Video, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);
        return (result, runner);
    }

    /// <summary>
    /// The contract subtask commits a script and a draft timeline on its branch; the others record the timeline on the
    /// branch they would merge.
    /// </summary>
    private sealed class ContractRunner(TempGitRepo repo, WorktreeManager worktrees, string data) : ISubtaskRunner
    {
        public Dictionary<string, string> TimelineSeenBy { get; } = [];

        public async Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            var id = request.Subtask.Id;
            if (request.MergeBranches.Count > 0)
            {
                TimelineSeenBy[id] = await repo.Git.RunCheckedAsync(repo.Path, ["show", $"{request.MergeBranches[0]}:timeline.json"]);
                return new SubtaskOutcome(id, id, true, null, null);
            }

            var path = Path.Combine(data, id);
            await worktrees.CreateBranchWorktreeAsync(repo.Path, path, request.Branch, repo.InitialCommit, ct);
            Directory.CreateDirectory(Path.Combine(path, "narration"));
            await File.WriteAllTextAsync(Path.Combine(path, "package.json"), """{"dependencies":{"hyperframes":"1"}}""", ct);
            await File.WriteAllTextAsync(Path.Combine(path, "timeline.json"),
                """{"fps":30,"width":1920,"height":1080,"scenes":[{"id":"a","anchors":["s1"]},{"id":"b","anchors":["s2"]}]}""", ct);
            await File.WriteAllTextAsync(Path.Combine(path, "narration", "script.md"), "[s1] Hello world.\n[s2] Bye now.\n", ct);
            var commit = await worktrees.CommitAllAsync(path, "write the contract", ct);
            await worktrees.RemoveWorktreeAsync(repo.Path, path, ct);
            return new SubtaskOutcome(id, id, true, null, commit?.Commit);
        }
    }

    /// <summary>Writes the measured words, as the last of the narration commands would.</summary>
    private sealed class FakeNarrator : ICommandRunner
    {
        private const string Words = """
            [{"word":"Hello","start":0.1,"end":0.5},{"word":"world","start":0.5,"end":1},
             {"word":"Bye","start":1.5,"end":1.8},{"word":"now","start":1.8,"end":2}]
            """;

        public List<IReadOnlyList<string>> Commands { get; } = [];
        public int ExitCode { get; set; }
        public int Python { get; set; }

        public async Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory,
            TimeSpan timeout, CancellationToken ct)
        {
            if (arguments is ["-c", ..])
                return new CommandResult(Python, false, false, TimeSpan.Zero, "", "");
            Commands.Add(arguments);
            if (ExitCode == 0)
                await File.WriteAllTextAsync(Path.Combine(workingDirectory, "narration", "words.json"), Words, ct);
            return new CommandResult(ExitCode, false, false, TimeSpan.Zero, "", "");
        }
    }
}
