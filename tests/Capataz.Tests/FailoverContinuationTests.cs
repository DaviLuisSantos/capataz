using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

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

    /// <summary>Runs <paramref name="edit"/> in the worktree; what it returns is the error of the provider, null when it finished.</summary>
    private sealed class EditWorker(string name, Func<string, Task<string?>> edit) : IWorker
    {
        public string Name => name;

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            var failure = await edit(workingDirectory);
            return new WorkerResult(failure is null ? 0 : 1, new TokenUsage(10, 0, 0, 5, 0), "Done.", false, false, TimeSpan.Zero,
                FailureReason: failure);
        }
    }

    /// <summary>Cancels the job once the first run came back, or when the second one is about to start.</summary>
    private sealed class CancellingRunner(ISubtaskRunner inner, CancellationTokenSource job, bool atSecondStart) : ISubtaskRunner
    {
        public int Runs { get; private set; }

        public async Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            Runs++;
            if (atSecondStart && Runs == 2)
                await job.CancelAsync();
            var outcome = await inner.RunAsync(request, ct);
            if (!atSecondStart && Runs == 1)
                await job.CancelAsync();
            return outcome;
        }
    }

    private static async Task<string> BranchesAsync(TempGitRepo repo) =>
        (await repo.Git.RunCheckedAsync(repo.Path, ["for-each-ref", "--format=%(refname:short)", "refs/capataz", "refs/heads/capataz"])).Trim();

    /// <summary>Only the repository itself is registered as a worktree.</summary>
    private static async Task AssertNoWorktreeLeftAsync(TempGitRepo repo) =>
        Assert.Single((await repo.Git.RunCheckedAsync(repo.Path, ["worktree", "list", "--porcelain"])).Split('\n'),
            line => line.StartsWith("worktree ", StringComparison.Ordinal));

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
        // Sent to a worker that had this subtask before: whoever takes it over must know.
        foreach (var (subtask, text) in new[] { ("A", "Keep the old name"), ("B", "Only for B") })
            await h.Store.AppendAsync(jobId, JobEventTypes.SubtaskSteered, new SubtaskSteered(subtask, "earlier", text, SteerMethods.Restart),
                new EventScope(jobId, subtask));

        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal("half", next.Found);
        Assert.Contains("## Work already started", next.Prompt);
        Assert.Contains("(stopped)", next.Prompt);
        Assert.Contains("stopped: its work is in commit ", next.Prompt);
        Assert.Contains("- Keep the old name", next.Prompt);
        Assert.DoesNotContain("Only for B", next.Prompt);
        var scheduled = (await h.JobStreamEventsAsync(jobId))
            .Where(e => e.Type == JobEventTypes.SubtaskScheduled)
            .Select(e => e.GetPayload<SubtaskScheduled>())
            .Select(s => $"{s.Worker} from {s.ContinuesFrom ?? "nobody"}")
            .ToList();
        Assert.Equal(["stopped from nobody", "takeover from stopped"], scheduled);
        var files = await FilesAsync(repo, Assert.Single(result.Branches));
        Assert.Contains("half.txt", files);
        Assert.Contains("rest.txt", files);
        Assert.Equal(JobScheduler.BranchName(jobId, "A"), await BranchesAsync(repo));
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

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_worker_that_went_mute_hands_the_partial_work_over()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var mute = new FakeWorkerOptions
        {
            Name = "mute", FileName = "half.txt", Content = "half\n", ExitCode = 1, FailureReason = StuckDetector.SilentReason(600),
        };
        var next = new TakeOverWorker("rest.txt");
        await using var h = await CoreHarness.CreateAsync(2, [next], mute);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = ["mute", "takeover"] });
        var plan = new Plan([new Subtask("A", "Title A", "Do A", ["half.txt", "rest.txt"], [], "done", "mute")]);

        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal("half", next.Found);
        Assert.Empty(h.Repair.Calls);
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

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Two_swaps_in_a_row_deliver_the_work_of_the_three_workers()
    {
        using var repo = await TempGitRepo.CreateAsync();
        // Which of the other two takes over first is up to the ranking, so what a run does goes by its order.
        var runs = 0;
        string[] writes = ["half.txt", "more.txt", "rest.txt"];
        var found = new List<string>();
        async Task<string?> EditAsync(string worktree)
        {
            var run = runs++;
            found.Add(string.Join(' ', writes.Where(f => File.Exists(Path.Combine(worktree, f)))));
            await File.WriteAllTextAsync(Path.Combine(worktree, writes[run]), $"run {run}\n");
            return run < 2 ? Stopped.FailureReason : null;
        }
        await using var h = await CoreHarness.CreateAsync(
            2, [new EditWorker("first", EditAsync), new EditWorker("second", EditAsync), new EditWorker("third", EditAsync)]);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = ["first", "second", "third"] });
        var plan = new Plan([new Subtask("A", "Title A", "Do A", writes, [], "done", "first")]);

        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal(["", "half.txt", "half.txt more.txt"], found);
        var scheduled = (await h.JobStreamEventsAsync(jobId))
            .Where(e => e.Type == JobEventTypes.SubtaskScheduled)
            .Select(e => e.GetPayload<SubtaskScheduled>())
            .ToList();
        Assert.Equal([null, scheduled[0].Worker, scheduled[1].Worker], scheduled.Select(s => s.ContinuesFrom).ToList());
        var delivered = (await h.SubtaskEventsAsync(jobId, "A")).Last(e => e.Type == EventTypes.ChangesCommitted).GetPayload<ChangesCommitted>();
        Assert.Equal(writes, delivered.Files);
        var branch = JobScheduler.BranchName(jobId, "A");
        Assert.Equal(branch, await BranchesAsync(repo));
        Assert.Equal(writes, await h.Worktrees.ChangedFilesAsync(repo.Path, repo.InitialCommit, branch));
        await AssertNoWorktreeLeftAsync(repo);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_partial_work_handed_over_has_the_contract_of_another_subtask_back()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var stopped = new EditWorker("trespasser", async worktree =>
        {
            File.Delete(Path.Combine(worktree, "README.md"));
            await File.WriteAllTextAsync(Path.Combine(worktree, "extra.motion.json"), "{}\n");
            await File.WriteAllTextAsync(Path.Combine(worktree, "half.txt"), "half\n");
            return Stopped.FailureReason;
        });
        List<string> found = [];
        var next = new EditWorker("heir", async worktree =>
        {
            found = [.. Directory.EnumerateFiles(worktree).Select(f => Path.GetFileName(f)).Where(f => f != ".git").Order(StringComparer.Ordinal)];
            await File.WriteAllTextAsync(Path.Combine(worktree, "rest.txt"), "rest\n");
            return null;
        });
        await using var h = await CoreHarness.CreateAsync(1, [stopped, next]);
        var (jobId, _) = await h.CreateJobAsync(repo);
        var runner = new QueuedSubtaskRunner(h.Store, h.Queue, h.Tasks, h.Hub);
        var request = new SubtaskRunRequest(
            jobId, new Subtask("A", "Title A", "Do A", ["half.txt", "rest.txt"], [], "done", "trespasser"), repo.Path, "Build the thing",
            "HEAD", repo.InitialCommit, JobScheduler.BranchName(jobId, "A"), [], null, 60,
            ContractFiles: ["README.md", "*.motion.json"]);

        var first = await runner.RunAsync(request, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.False(first.Succeeded);
        Assert.NotNull(first.PartialCommit);
        Assert.Equal(["half.txt"], first.ChangedFiles);
        Assert.Equal(["half.txt"], await h.Worktrees.ChangedFilesAsync(repo.Path, repo.InitialCommit, first.PartialCommit));

        var second = await runner.RunAsync(request with
        {
            Subtask = request.Subtask with { Worker = "heir" },
            Continues = new PriorAttempt("trespasser", request.Branch, first.Reason!, first.ChangedFiles!),
        }, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.True(second.Succeeded, second.Reason);
        Assert.Equal(["README.md", "half.txt"], found);
        Assert.Equal(["half.txt", "rest.txt"], await h.Worktrees.ChangedFilesAsync(repo.Path, repo.InitialCommit, request.Branch));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Slow")]
    public async Task A_job_cancelled_between_two_workers_leaves_no_branch_nor_worktree(bool atSecondStart)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Stopped);
        using var cancel = new CancellationTokenSource();
        var runner = new CancellingRunner(new QueuedSubtaskRunner(h.Store, h.Queue, h.Tasks, h.Hub), cancel, atSecondStart);
        var options = Options.Create(h.Options);
        // The worker that takes over only ends when it is cancelled.
        var registry = new WorkerRegistry([new FakeWorker(Stopped), new FakeWorker(new FakeWorkerOptions { Name = "fake-slow" })]);
        var scheduler = Build.JobScheduler(runner, h.Store, h.Repair, h.Guard, h.Policy, Build.WorkerCatalog(registry, options),
            worktrees: h.Worktrees, options: options, paths: h.Paths);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = ["stopped", "fake-slow"] });
        var plan = new Plan([new Subtask("A", "Title A", "Do A", ["half.txt"], [], "done", "stopped")]);

        var result = await scheduler.RunAsync(jobId, plan, job, 60, cancel.Token).WaitAsync(TestTimeouts.Flow);

        Assert.True(result.Cancelled);
        Assert.Equal(atSecondStart ? 2 : 1, runner.Runs);
        // The first worker did leave something behind to clean up.
        Assert.Contains(await h.SubtaskEventsAsync(jobId, "A"), e => e.Type == EventTypes.ChangesCommitted);
        Assert.Equal("", await BranchesAsync(repo));
        await AssertNoWorktreeLeftAsync(repo);
    }
}
