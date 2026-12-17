using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>
/// A failover reruns the subtask on the same branch name: the branch the failed attempt left behind must not stop the
/// next worker from creating its worktree.
/// </summary>
public class FailoverBranchTests
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task Failover_runs_the_next_worker_on_a_fresh_branch()
    {
        using var repo = await TempGitRepo.CreateAsync();
        // A provider refusal that is not an empty balance: the scheduler switches worker instead of stopping.
        var refused = new FakeWorkerOptions
        {
            Name = "fake-refused", MakeChanges = false, ExitCode = 1, FinalMessage = "",
            ErrorTail = "Error: invalid api key",
        };
        await using var h = await CoreHarness.CreateAsync(2, refused);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = ["fake-refused", "fake"] });
        var subtask = new Subtask("A", "Title A", "Do A", ["A.txt"], [], "done", "fake-refused");

        var result = await h.Scheduler.RunAsync(jobId, new Plan([subtask]), job, 60, CancellationToken.None)
            .WaitAsync(TestTimeouts.Flow);

        Assert.True(result.Succeeded, result.FailureReason);
        var scheduled = (await h.Store.ReadJobAsync(jobId))
            .Where(e => e.Type == JobEventTypes.SubtaskScheduled)
            .Select(e => e.GetPayload<SubtaskScheduled>().Worker)
            .ToList();
        Assert.Equal(["fake-refused", "fake"], scheduled);
        var branch = Assert.Single(result.Branches);
        var files = await repo.Git.RunCheckedAsync(repo.Path, ["ls-tree", "--name-only", branch]);
        Assert.Contains("FAKE_WORKER.txt", files);
    }
}
