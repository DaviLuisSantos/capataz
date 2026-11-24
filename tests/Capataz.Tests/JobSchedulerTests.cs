using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class JobSchedulerTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);

    private static Subtask S(string id, string worker = "fake", params string[] dependsOn) =>
        new(id, $"Title {id}", $"Do {id}", [$"{id}.txt"], dependsOn, "done", worker);

    private static Plan P(params Subtask[] subtasks) => new(subtasks);

    private static TaskEvent Single(IEnumerable<TaskEvent> events, string type) => events.Single(e => e.Type == type);

    [Fact]
    public async Task Dependencies_run_in_order_and_independent_subtasks_overlap()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, new FakeWorkerOptions { Name = "fake-delay-a", FileName = "a.txt", Delay = TimeSpan.FromMilliseconds(400) },
            new FakeWorkerOptions { Name = "fake-delay-b", FileName = "b.txt", Delay = TimeSpan.FromMilliseconds(400) },
            new FakeWorkerOptions { Name = "fake-delay-c", FileName = "c.txt", Delay = TimeSpan.FromMilliseconds(400) });
        var (jobId, job) = await h.CreateJobAsync(repo);

        var plan = P(S("A", "fake-delay-a"), S("B", "fake-delay-b"), S("C", "fake-delay-c", "A", "B"));
        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeout);
        Assert.True(result.Succeeded, result.FailureReason);
        Assert.True(result.Succeeded);
        Assert.False(result.Cancelled);
        Assert.Equal(["A", "B", "C"], result.Completed);
        Assert.Equal([.. new[] { "A", "B", "C" }.Select(id => JobScheduler.BranchName(jobId, id))], result.Branches);

        var a = await h.SubtaskEventsAsync(jobId, "A");
        var b = await h.SubtaskEventsAsync(jobId, "B");
        var c = await h.SubtaskEventsAsync(jobId, "C");
        var cStarted = Single(c, EventTypes.WorkerStarted);
        foreach (var dep in new[] { a, b })
        {
            var finished = Single(dep, EventTypes.WorkerFinished);
            Assert.True(finished.Id < cStarted.Id);
            Assert.True(finished.OccurredAt <= cStarted.OccurredAt);
        }
        // A and B ran at the same time (MaxConcurrency = 2).
        Assert.True(Single(a, EventTypes.WorkerStarted).Id < Single(b, EventTypes.WorkerFinished).Id);
        Assert.True(Single(b, EventTypes.WorkerStarted).Id < Single(a, EventTypes.WorkerFinished).Id);

        var scheduled = (await h.JobStreamEventsAsync(jobId)).Where(e => e.Type == JobEventTypes.SubtaskScheduled)
            .Select(e => e.GetPayload<SubtaskScheduled>()).ToDictionary(s => s.SubtaskId);
        Assert.Equal([JobScheduler.BranchName(jobId, "A"), JobScheduler.BranchName(jobId, "B")], scheduled["C"].MergeBranches);
        Assert.Empty(scheduled["A"].MergeBranches);
    }

    [Fact]
    public async Task Concurrency_is_limited_by_the_queue_not_the_scheduler()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, new FakeWorkerOptions { Name = "fake-delay", FileName = "d.txt", Delay = TimeSpan.FromMilliseconds(600) });
        var (jobId, job) = await h.CreateJobAsync(repo);

        var plan = P(S("A", "fake-delay"), S("B", "fake-delay"), S("C", "fake-delay"), S("D", "fake-delay"));
        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeout);
        Assert.True(result.Succeeded);

        var running = 0;
        var max = 0;
        foreach (var e in (await h.Store.ReadJobAsync(jobId)).Where(e => e.Type is EventTypes.WorkerStarted or EventTypes.WorkerFinished))
        {
            running += e.Type == EventTypes.WorkerStarted ? 1 : -1;
            max = Math.Max(max, running);
        }
        Assert.Equal(2, max);
    }

    [Fact]
    public async Task Failure_skips_transitive_dependents_and_fails_the_result()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo);

        var plan = P(S("A", "fake-noop"), S("B", "fake", "A"), S("C", "fake", "B"));
        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(result.Succeeded);
        Assert.False(result.Cancelled);
        Assert.Empty(result.Completed);
        Assert.Contains("subtask A failed", result.FailureReason);
        Assert.Contains("without changing any file", result.FailureReason);

        var skipped = (await h.JobStreamEventsAsync(jobId)).Where(e => e.Type == JobEventTypes.SubtaskSkipped)
            .Select(e => e.GetPayload<SubtaskSkipped>()).ToDictionary(s => s.SubtaskId);
        Assert.Equal(["B", "C"], skipped.Keys.Order());
        Assert.All(skipped.Values, s => Assert.Equal("dependency A failed", s.Reason));
        // Skipped subtasks never became tasks.
        Assert.Empty(await h.SubtaskEventsAsync(jobId, "B"));
    }

    [Fact]
    public async Task Merge_conflict_fails_the_dependent_subtask()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo);

        // "fake" writes FAKE_WORKER.txt with the prompt as content; the prompts differ, so the branches conflict.
        var plan = P(S("A"), S("B"), S("C", "fake", "A", "B"));
        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(result.Succeeded);
        Assert.Equal(["A", "B"], result.Completed.Order());
        Assert.Contains("subtask C failed", result.FailureReason);
        Assert.Contains("merge conflict with capataz/job-", result.FailureReason);
        Assert.Contains("FAKE_WORKER.txt", result.FailureReason);

        var c = await h.SubtaskEventsAsync(jobId, "C");
        Assert.Contains("merge conflict", Single(c, EventTypes.TaskFailed).GetPayload<TaskFailed>().Reason);
        Assert.DoesNotContain(c, e => e.Type == EventTypes.WorkerStarted);
        Assert.False(Directory.Exists(h.Paths.TaskWorktree(c[0].TaskId)));
    }

    [Fact]
    public async Task Merged_branches_expose_the_files_of_every_dependency()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2,
            new FakeWorkerOptions { Name = "fake-a", FileName = "a.txt" },
            new FakeWorkerOptions { Name = "fake-b", FileName = "b.txt" },
            new FakeWorkerOptions { Name = "fake-c", FileName = "c.txt" });
        var (jobId, job) = await h.CreateJobAsync(repo);

        var plan = P(S("A", "fake-a"), S("B", "fake-b"), S("C", "fake-c", "A", "B"));
        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeout);
        Assert.True(result.Succeeded, result.FailureReason);

        var branchC = result.Branches[2];
        var files = (await repo.Git.RunCheckedAsync(repo.Path, ["ls-tree", "-r", "--name-only", branchC])).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Contains("a.txt", files);
        Assert.Contains("b.txt", files);
        Assert.Contains("c.txt", files);

        var c = await h.SubtaskEventsAsync(jobId, "C");
        var created = Single(c, EventTypes.WorktreeCreated).GetPayload<WorktreeCreated>();
        Assert.Equal(branchC, created.Branch);
        Assert.NotNull(created.HeadCommit);
        Assert.Equal(result.Branches.Take(2).ToList(), created.MergedBranches!.ToList());
        // The main checkout is untouched.
        Assert.False(File.Exists(Path.Combine(repo.Path, "a.txt")));
    }

    [Fact]
    public async Task Cancellation_cancels_running_subtasks_and_skips_pending_ones()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo);

        var plan = P(S("A", "fake-slow"), S("B", "fake", "A"), S("C", "fake-slow"));
        using var cts = new CancellationTokenSource();
        var run = h.Scheduler.RunAsync(jobId, plan, job, 600, cts.Token);

        Assert.True(await h.WaitUntilAsync(async () =>
            (await h.Store.ReadJobAsync(jobId)).Count(e => e.Type == EventTypes.WorkerStarted) == 2));
        await cts.CancelAsync();
        var result = await run.WaitAsync(TestTimeout);

        Assert.True(result.Cancelled);
        Assert.False(result.Succeeded);
        Assert.Empty(result.Completed);

        foreach (var id in new[] { "A", "C" })
        {
            var events = await h.SubtaskEventsAsync(jobId, id);
            Assert.Equal(EventTypes.TaskCancelled, events[^1].Type);
            Assert.False(Directory.Exists(h.Paths.TaskWorktree(events[0].TaskId)));
        }
        var skipped = (await h.JobStreamEventsAsync(jobId)).Where(e => e.Type == JobEventTypes.SubtaskSkipped)
            .Select(e => e.GetPayload<SubtaskSkipped>()).ToList();
        var b = Assert.Single(skipped);
        Assert.Equal(("B", "job cancelled"), (b.SubtaskId, b.Reason));
        Assert.Empty(await h.SubtaskEventsAsync(jobId, "B"));
    }

    [Fact]
    public async Task Subtask_without_build_command_is_approved_without_verification()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo, buildCommand: null);

        var result = await h.Scheduler.RunAsync(jobId, P(S("A")), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(result.Succeeded, result.FailureReason);
        var events = await h.SubtaskEventsAsync(jobId, "A");
        Assert.DoesNotContain(events, e => e.Type is EventTypes.VerifyStarted or EventTypes.VerifyFinished);
        var completed = Single(events, EventTypes.TaskCompleted).GetPayload<TaskCompleted>();
        Assert.True(completed.Approved);
        Assert.False(completed.Verified);
    }

    [Fact]
    public async Task Failing_build_command_fails_the_subtask()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();

        var (okJob, okCreated) = await h.CreateJobAsync(repo, buildCommand: "exit 0");
        var ok = await h.Scheduler.RunAsync(okJob, P(S("A")), okCreated, 60, CancellationToken.None).WaitAsync(TestTimeout);
        Assert.True(ok.Succeeded, ok.FailureReason);
        Assert.True(Single(await h.SubtaskEventsAsync(okJob, "A"), EventTypes.TaskCompleted).GetPayload<TaskCompleted>().Verified);

        var (jobId, job) = await h.CreateJobAsync(repo, buildCommand: "exit 1");
        var result = await h.Scheduler.RunAsync(jobId, P(S("A"), S("B", "fake", "A")), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(result.Succeeded);
        Assert.True(result.FailureReason!.Contains("subtask A failed: build failed"), result.FailureReason);
        var events = await h.SubtaskEventsAsync(jobId, "A");
        Assert.False(Single(events, EventTypes.TaskCompleted).GetPayload<TaskCompleted>().Approved);
        var skipped = (await h.JobStreamEventsAsync(jobId)).Single(e => e.Type == JobEventTypes.SubtaskSkipped).GetPayload<SubtaskSkipped>();
        Assert.Equal("B", skipped.SubtaskId);
    }
}
