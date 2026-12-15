using Capataz.Core.Api;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Projects;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>The reproduction check through the job runner: it records job.repro and holds the auto-merge, never fails the job.</summary>
public class ReproFlowTests
{
    private static readonly TimeSpan TestTimeout = TestTimeouts.Flow;

    private const string NeedsTheFix = "git cat-file -e HEAD:fix.txt";
    private const string NeedsTheTestFile = "git cat-file -e HEAD:bug.test.txt";

    private static Subtask TestWriter() =>
        new("t", "Write the test", "Write the reproduction test", [], [], "The test exists.", "fake-t");

    private static Subtask Fixer() =>
        new("f", "Fix the bug", "Fix the bug", [], [], "The bug is fixed.", "fake-f");

    private static Task<CoreHarness> HarnessAsync() =>
        CoreHarness.CreateAsync(2,
            new FakeWorkerOptions { Name = "fake-t", FileName = "bug.test.txt" },
            new FakeWorkerOptions { Name = "fake-f", FileName = "fix.txt" });

    private static async Task<(JobState State, List<TaskEvent> Events)> RunAsync(
        CoreHarness h, TempGitRepo repo, Plan plan, string testCommand, bool reproTest = true)
    {
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Fix the bug in the parser", configure: j => j with
        {
            AllowedWorkers = ["fake-t", "fake-f"],
            TestCommand = testCommand,
            ReproTest = reproTest,
        });
        var projects = new ProjectStore(h.Paths, h.Worktrees);
        await projects.SaveAutoMergeAsync(repo.Path, true);
        var options = Options.Create(h.Options);
        var runner = new JobRunner(
            new FakeLead().Enqueue(plan), h.Scheduler, h.Store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(h.Worktrees, h.Paths, h.Store),
            new JobVerifier(new Capataz.Core.Verification.Verifier(h.Worktrees), h.Worktrees, h.Store, options, h.Paths),
            h.Repair, h.Worktrees, h.Paths, h.Guard, policy: h.Policy, merger: new BranchMerger(new GitClient()), projects: projects);

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var events = await h.JobStreamEventsAsync(jobId);
        return (JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow), events);
    }

    [Fact]
    public async Task A_test_that_fails_without_the_fix_reproduces_the_bug_and_the_auto_merge_goes_on()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await HarnessAsync();

        var (state, events) = await RunAsync(h, repo, new Plan([TestWriter(), Fixer()]), NeedsTheFix);

        Assert.Equal(JobStatus.Completed, state.Status);
        var repro = events.Single(e => e.Type == JobEventTypes.JobRepro).GetPayload<ReproChecked>();
        Assert.Equal(ReproOutcomes.Reproduced, repro.Outcome);
        Assert.Contains("bug.test.txt", repro.TestFiles);
        Assert.Equal(ReproOutcomes.Reproduced, state.Repro?.Outcome);
        Assert.Equal(MergeStatuses.Merged, state.AutoMerge?.Status);
    }

    [Fact]
    public async Task A_fix_without_a_test_holds_the_auto_merge_but_the_job_completes()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await HarnessAsync();

        var (state, events) = await RunAsync(h, repo, new Plan([Fixer()]), NeedsTheFix);

        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.Equal(ReproOutcomes.NoTests, events.Single(e => e.Type == JobEventTypes.JobRepro).GetPayload<ReproChecked>().Outcome);
        Assert.Equal(MergeStatuses.Skipped, state.AutoMerge?.Status);
        Assert.Contains("nenhum teste de reprodução foi escrito", state.AutoMerge?.Message);
    }

    [Fact]
    public async Task A_test_that_passes_without_the_fix_holds_the_auto_merge()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await HarnessAsync();

        var (state, events) = await RunAsync(h, repo, new Plan([TestWriter(), Fixer()]), NeedsTheTestFile);

        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.Equal(ReproOutcomes.NotReproduced, events.Single(e => e.Type == JobEventTypes.JobRepro).GetPayload<ReproChecked>().Outcome);
        Assert.Equal(MergeStatuses.Skipped, state.AutoMerge?.Status);
        Assert.Contains("os testes novos passam sem a correção", state.AutoMerge?.Message);
    }

    [Fact]
    public async Task Without_the_reproduction_flag_nothing_is_checked()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await HarnessAsync();

        var (state, events) = await RunAsync(h, repo, new Plan([Fixer()]), NeedsTheFix, reproTest: false);

        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.JobRepro);
        Assert.Equal(MergeStatuses.Merged, state.AutoMerge?.Status);
    }
}
