using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>A worker that takes over from one its provider stopped continues what that one left, on the same branch.</summary>
public class FailoverContinuationTests
{
    private static readonly FakeWorkerOptions Stopped = new()
    {
        Name = "stopped", FileName = "half.txt", Content = "half\n", ExitCode = 1,
        FailureReason = "Third-party quota reached. Resets in 114h59m23s.",
    };

    /// <summary>Keeps what it was given and writes <paramref name="file"/>, when there is one.</summary>
    private sealed class TakeOverWorker(string? file) : IWorker
    {
        public string Name => "takeover";
        public string? Prompt { get; private set; }
        public string? Found { get; private set; }

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            Prompt = prompt;
            var half = Path.Combine(workingDirectory, "half.txt");
            Found = File.Exists(half) ? (await File.ReadAllTextAsync(half, cancellationToken)).Trim() : null;
            if (file is not null)
                await File.WriteAllTextAsync(Path.Combine(workingDirectory, file), "done\n", cancellationToken);
            return new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), "Done.", false, false, TimeSpan.Zero);
        }
    }

    private static async Task<IReadOnlyList<string>> FilesAsync(TempGitRepo repo, string branch) =>
        (await repo.Git.RunCheckedAsync(repo.Path, ["ls-tree", "-r", "--name-only", branch]))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_next_worker_continues_the_partial_work_of_the_one_out_of_quota()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var next = new TakeOverWorker("rest.txt");
        await using var h = await CoreHarness.CreateAsync(2, [next], Stopped);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = ["stopped", "takeover"] });
        var plan = new Plan([new Subtask("A", "Title A", "Do A", ["half.txt", "rest.txt"], [], "done", "stopped")]);

        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal("half", next.Found);
        Assert.Contains("## Work already started", next.Prompt);
        Assert.Contains("(stopped)", next.Prompt);
        var scheduled = (await h.JobStreamEventsAsync(jobId))
            .Where(e => e.Type == JobEventTypes.SubtaskScheduled)
            .Select(e => e.GetPayload<SubtaskScheduled>())
            .Select(s => $"{s.Worker} from {s.ContinuesFrom ?? "nobody"}")
            .ToList();
        Assert.Equal(["stopped from nobody", "takeover from stopped"], scheduled);
        var files = await FilesAsync(repo, Assert.Single(result.Branches));
        Assert.Contains("half.txt", files);
        Assert.Contains("rest.txt", files);
        var branches = await repo.Git.RunCheckedAsync(repo.Path, ["branch", "--list", "capataz/*", "--format=%(refname:short)"]);
        Assert.Equal(JobScheduler.BranchName(jobId, "A"), branches.Trim());
    }

    /// <summary>Codex and the command workers say it only by the exit code and the end of their stderr.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_quota_error_told_only_by_the_exit_code_hands_the_partial_work_over()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var exited = new FakeWorkerOptions
        {
            Name = "exited", FileName = "half.txt", Content = "half\n", ExitCode = 1, ErrorTail = "You've hit your weekly limit",
        };
        var next = new TakeOverWorker("rest.txt");
        await using var h = await CoreHarness.CreateAsync(2, [next], exited);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = ["exited", "takeover"] });
        var plan = new Plan([new Subtask("A", "Title A", "Do A", ["half.txt", "rest.txt"], [], "done", "exited")]);

        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal("half", next.Found);
        var failed = Assert.Single(await h.SubtaskEventsAsync(jobId, "A"), e => e.Type == EventTypes.TaskFailed).GetPayload<TaskFailed>();
        Assert.Equal(FailureClass.QuotaExhausted, FailureClassifier.Classify(failed.Reason).Class);
        var files = await FilesAsync(repo, Assert.Single(result.Branches));
        Assert.Contains("half.txt", files);
        Assert.Contains("rest.txt", files);
    }

    /// <summary>The dependency is merged under the partial work: its files are not counted as the subtask's.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task Partial_work_with_nothing_left_to_do_is_the_delivery()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var next = new TakeOverWorker(null);
        await using var h = await CoreHarness.CreateAsync(2, [next], Stopped);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = ["stopped", "takeover"] });
        var plan = new Plan(
        [
            new Subtask("A", "Title A", "Do A", ["FAKE_WORKER.txt"], [], "done", "fake"),
            new Subtask("B", "Title B", "Do B", ["half.txt"], ["A"], "done", "stopped"),
        ]);

        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Empty(h.Repair.Calls);
        var delivered = (await h.SubtaskEventsAsync(jobId, "B")).Last(e => e.Type == EventTypes.ChangesCommitted).GetPayload<ChangesCommitted>();
        Assert.Equal(["half.txt"], delivered.Files);
        var branch = JobScheduler.BranchName(jobId, "B");
        Assert.Equal(delivered.Commit, (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", branch])).Trim());
        var files = await FilesAsync(repo, branch);
        Assert.Contains("half.txt", files);
        Assert.Contains("FAKE_WORKER.txt", files);
    }
}
