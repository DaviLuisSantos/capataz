using Capataz.Core.Api;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Projects;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>
/// What the job runner does not repeat: a test run already made on the same commit (a successful repair, a race winner)
/// and the review step, which always ends (a critic with no answer is recorded as skipped). Also the second review after
/// a fix made for the critic, which can release the auto-merge.
/// </summary>
public sealed class JobRunnerReuseTests : IDisposable
{
    private static readonly TimeSpan TestTimeout = TestTimeouts.Flow;

    private const string Passing = "git cat-file -e HEAD:README.md";

    private readonly TempDir _data = new("capataz-reuse");

    public void Dispose() => _data.Dispose();

    private string CounterFile => Path.Combine(_data.Path, "test-runs.txt");

    /// <summary>A test command that records each run in <see cref="CounterFile"/> and then runs <paramref name="check"/>.</summary>
    private string Counting(string check) => $"echo x>>\"{CounterFile}\" && {check}";

    private int TestRuns => File.Exists(CounterFile)
        ? File.ReadAllLines(CounterFile).Count(l => !string.IsNullOrWhiteSpace(l))
        : 0;

    private static JobRunner Runner(
        CoreHarness h, ILead lead, IRepairEngine repair, IDiffCritic? critic = null, ProjectStore? projects = null)
    {
        var options = Options.Create(h.Options);
        return new JobRunner(
            lead, h.Scheduler, h.Store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(h.Worktrees, h.Paths, h.Store),
            new JobVerifier(new Verifier(h.Worktrees), h.Worktrees, h.Store, options, h.Paths),
            repair, h.Worktrees, h.Paths, h.Guard, policy: h.Policy, critic: critic,
            merger: projects is null ? null : new BranchMerger(new GitClient()), projects: projects);
    }

    private static async Task<(JobState State, List<TaskEvent> Events)> ResultAsync(CoreHarness h, string jobId) =>
        (JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow), await h.JobStreamEventsAsync(jobId));

    private static List<JobVerifyFinished> Verifications(IEnumerable<TaskEvent> events) =>
        [.. events.Where(e => e.Type == JobEventTypes.JobVerifyFinished).Select(e => e.GetPayload<JobVerifyFinished>())];

    [Fact]
    public async Task After_an_approved_repair_the_tests_run_once()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var repair = new CommittingRepairEngine(h.Worktrees, _data.Path, "fixed.txt");
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with
        {
            SkipPlan = true, TestCommand = Counting("git cat-file -e HEAD:fixed.txt"),
        });

        await Runner(h, new FakeLead(), repair).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var (state, events) = await ResultAsync(h, jobId);
        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.Equal(RepairKind.IntegrationTest, Assert.Single(repair.Requests).Kind);
        // The failing run on the integration commit; the repaired commit was tested by the repair engine.
        Assert.Equal(1, TestRuns);
        var finished = Verifications(events);
        Assert.Equal([false, true], finished.Select(f => f.Passed));
        Assert.Equal([false, true], finished.Select(f => f.Reused));
        var started = events.Where(e => e.Type == JobEventTypes.JobVerifyStarted).Select(e => e.GetPayload<JobVerifyStarted>()).ToList();
        Assert.Equal(state.IntegrationCommit, started[^1].Commit);
    }

    [Fact]
    public async Task The_race_winner_is_not_tested_again_after_its_integration()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(3, CoreHarness.RaceWorkers());
        string[] workers = ["fake-a", "fake-b", "fake-c"];
        h.SetModelFamilies(workers);
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Add the files", configure: j => j with
        {
            // Only the contestant that writes b.txt passes, and only its runs are counted (the runs go at once).
            AllowedWorkers = workers, Race = workers.Length, TestCommand = $"git cat-file -e HEAD:b.txt && echo x>>\"{CounterFile}\"",
        });

        await Runner(h, new FakeLead(), h.Repair).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var (state, events) = await ResultAsync(h, jobId);
        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.Equal("race-2", state.Race?.Winner);
        // The winner's run in the race; none after its integration.
        Assert.Equal(1, TestRuns);
        var finished = Assert.Single(Verifications(events));
        Assert.True(finished.Passed);
        Assert.True(finished.Reused);
        Assert.Empty(h.Repair.Calls);
    }

    [Fact]
    public async Task A_critic_without_an_answer_ends_the_review_as_skipped()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var critic = new ScriptedCritic(_ => null);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { SkipPlan = true, Review = true, TestCommand = Passing });

        await Runner(h, new FakeLead(), h.Repair, critic).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var (state, events) = await ResultAsync(h, jobId);
        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.Single(critic.Calls);
        Assert.Single(events, e => e.Type == JobEventTypes.CriticStarted);
        var finished = Assert.Single(events, e => e.Type == JobEventTypes.CriticFinished).GetPayload<CriticFinished>();
        Assert.NotNull(finished.Skipped);
        Assert.True(finished.Review.Approved);
        Assert.Empty(finished.Review.Findings);
        Assert.Equal(finished.Skipped, state.ReviewSkipped);
    }

    [Fact]
    public async Task A_critic_that_fails_ends_the_review_as_skipped_and_the_job_completes()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var critic = new ScriptedCritic(_ => throw new InvalidOperationException("no CLI"));
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { SkipPlan = true, Review = true, TestCommand = Passing });

        await Runner(h, new FakeLead(), h.Repair, critic).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var (state, events) = await ResultAsync(h, jobId);
        Assert.Equal(JobStatus.Completed, state.Status);
        var finished = Assert.Single(events, e => e.Type == JobEventTypes.CriticFinished).GetPayload<CriticFinished>();
        Assert.Contains("no CLI", finished.Skipped);
    }

    [Theory]
    [InlineData(true, MergeStatuses.Merged)]
    [InlineData(false, MergeStatuses.Skipped)]
    public async Task A_fix_for_the_critic_is_reviewed_once_more_and_merged_when_it_passes(bool secondApproves, string status)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Critic.AutoRepairBlocking = true;
        var projects = new ProjectStore(h.Paths, h.Worktrees);
        await projects.SaveAutoMergeAsync(repo.Path, true);
        var repair = new CommittingRepairEngine(h.Worktrees, _data.Path, "fixed.txt");
        var calls = 0;
        var critic = new ScriptedCritic(_ => Interlocked.Increment(ref calls) == 1 || !secondApproves
            ? new CriticReview(false, "bad", [new CriticFinding("blocking", "FAKE_WORKER.txt", "wrong")], "codex", 1)
            : new CriticReview(true, "good", [], "codex", 1));
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { SkipPlan = true, Review = true, TestCommand = Passing });

        await Runner(h, new FakeLead(), repair, critic, projects)
            .RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var (state, events) = await ResultAsync(h, jobId);
        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.Equal(RepairKind.CriticFeedback, Assert.Single(repair.Requests).Kind);
        Assert.Equal(2, critic.Calls.Count);
        Assert.Contains("fixed.txt", critic.Calls[1].Diff);
        Assert.Equal(2, events.Count(e => e.Type == JobEventTypes.CriticFinished));
        // The repair engine tested its commit: the result is recorded, not run again.
        Assert.Equal([false, true], Verifications(events).Select(f => f.Reused));
        Assert.Equal(status, state.AutoMerge?.Status);
        if (!secondApproves)
            Assert.Contains("the review found problems", state.AutoMerge?.Message);
    }

    /// <summary>Commits <c>file</c> on the branch it is asked to repair and reports success, as a repair that passed its tests.</summary>
    private sealed class CommittingRepairEngine(WorktreeManager worktrees, string dataDir, string file) : IRepairEngine
    {
        private readonly List<RepairRequest> _requests = [];

        public IReadOnlyList<RepairRequest> Requests
        {
            get { lock (_requests) return [.. _requests]; }
        }

        public async Task<RepairOutcome> RepairAsync(RepairRequest request, ILogger? log, CancellationToken ct)
        {
            lock (_requests)
                _requests.Add(request);
            var path = Path.Combine(dataDir, "repair-" + Guid.NewGuid().ToString("N")[..8]);
            await worktrees.CreateWorktreeOnBranchAsync(request.RepoPath, path, request.Branch, ct);
            try
            {
                await File.WriteAllTextAsync(Path.Combine(path, file), "fixed\n", ct);
                var commit = await worktrees.CommitAllAsync(path, "fix", ct);
                return new RepairOutcome(true, commit!.Commit, 1, 0, ["tests passed"], null, 0m, 0m, null);
            }
            finally
            {
                await worktrees.RemoveWorktreeAsync(request.RepoPath, path);
            }
        }
    }

    private sealed class ScriptedCritic(Func<CriticRequest, CriticReview?> answer) : IDiffCritic
    {
        private readonly List<CriticRequest> _calls = [];

        public IReadOnlyList<CriticRequest> Calls
        {
            get { lock (_calls) return [.. _calls]; }
        }

        public Task<CriticReview?> ReviewAsync(CriticRequest request, CancellationToken ct)
        {
            lock (_calls)
                _calls.Add(request);
            return Task.FromResult(answer(request));
        }
    }
}
