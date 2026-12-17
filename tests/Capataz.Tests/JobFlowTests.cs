using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>End-to-end through the HTTP API with a fake lead, fake workers and a real git repository.</summary>
public class JobFlowTests : IClassFixture<JobFlowTests.Host>
{
    public sealed class Host : IDisposable
    {
        public CapatazFactory Factory { get; } = new();
        public HttpClient Client { get; }
        public Host()
        {
            Factory.Settings["Capataz:VerifyOnlyAtEnd"] = "false";
            Client = Factory.CreateClient();
        }
        public void Dispose() => Factory.Dispose();
    }

    private const string PassingBuild = "git cat-file -e HEAD:README.md";

    private readonly CapatazFactory _factory;
    private readonly HttpClient _client;
    private FakeLead Lead => _factory.Lead;

    public JobFlowTests(Host host)
    {
        _factory = host.Factory;
        _client = host.Client;
        Lead.Reset();
        _factory.ResetWorkers();
    }

    private static Subtask S(string id, string worker, params string[] dependsOn) =>
        new(id, $"Subtask {id}", $"Do {id}", [$"{id}.txt"], dependsOn, $"{id} exists", worker);

    private static Plan P(params Subtask[] subtasks) => new(subtasks, "A plan");

    private Task<JobState> CreateJobAsync(
        string repo, string[] workers, string? buildCommand = null, bool planOnly = false, string prompt = "Build the thing",
        string testCommand = PassingBuild) =>
        _client.CreateJobAsync(new
        {
            repoPath = repo,
            prompt,
            testCommand,
            buildCommand,
            allowedWorkers = workers,
            planOnly,
        });

    [Fact]
    public async Task Plan_only_job_completes_without_tasks()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Lead.Enqueue(P(S("A", "fake")));

        var created = await CreateJobAsync(repo.Path, ["fake"], planOnly: true);
        // POST /jobs answers while the job is still preparing; job.accepted comes before job.created.
        Assert.Equal(JobStatus.Preparing, created.Status);
        Assert.True(created.PlanOnly);

        var frames = await _client.ReadJobEventsAsync(created.Id);
        Assert.Equal(
            [JobEventTypes.JobAccepted, JobEventTypes.JobCreated, JobEventTypes.PlanRequested, JobEventTypes.PlanCreated, JobEventTypes.JobCompleted],
            frames.DurableTypes());

        var job = await _client.WaitForJobTerminalAsync(created.Id);
        Assert.Equal(JobStatus.Planned, job.Status);
        Assert.Equal(1, Lead.Calls);
        Assert.Equal("A plan", job.Plan!.Summary);
        Assert.Equal(SubtaskStatus.Pending, Assert.Single(job.Subtasks).Status);
        Assert.Equal(0.01m, job.LeadCostUsd);
        Assert.Equal(new[] { "fake" }, job.AllowedWorkers);
        Assert.Equal(repo.InitialCommit, job.BaseCommit);

        var events = await _factory.Services.GetRequiredService<IEventStore>().ReadJobAsync(created.Id);
        Assert.DoesNotContain(events, e => e.Type == EventTypes.TaskCreated);
    }

    [Fact]
    public async Task Job_with_three_subtasks_runs_to_completion_with_full_sse()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Lead.Enqueue(P(S("A", "fake-a"), S("B", "fake-b"), S("C", "fake-c", "A", "B")));

        var created = await CreateJobAsync(repo.Path, ["fake-a", "fake-b", "fake-c"], PassingBuild);
        var frames = await _client.ReadJobEventsAsync(created.Id);

        var durable = frames.Where(f => f.Id is not null).ToList();
        Assert.Equal(JobEventTypes.JobCompleted, durable[^1].Event);
        var ids = durable.Select(f => long.Parse(f.Id!)).ToList();
        Assert.Equal(ids.Order(), ids);
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.All(durable, f =>
        {
            Assert.Equal(created.Id, f.Data.GetProperty("jobId").GetString());
            Assert.Equal(long.Parse(f.Id!), f.Data.GetProperty("id").GetInt64());
            Assert.True(f.Data.TryGetProperty("taskId", out _) && f.Data.TryGetProperty("seq", out _) && f.Data.TryGetProperty("payload", out _));
        });
        Assert.Equal(3, durable.Count(f => f.Event == JobEventTypes.SubtaskScheduled));
        Assert.Equal(3, durable.Count(f => f.Event == EventTypes.TaskCreated));
        Assert.Equal(3, durable.Count(f => f.Event == EventTypes.TaskCompleted));
        Assert.Equal(3, durable.Count(f => f.Event == EventTypes.VerifyFinished));
        foreach (var f in durable.Where(f => f.Event.StartsWith("task.") || f.Event.StartsWith("worker.")))
            Assert.Contains(f.Data.GetProperty("subtaskId").GetString(), new[] { "A", "B", "C" });
        // Live worker output is part of the job stream too, without an id.
        Assert.Contains(frames, f => f.Id is null && f.Event == EventTypes.WorkerOutput && f.Data.GetProperty("jobId").GetString() == created.Id);

        // C waited for A and B.
        var completedOrder = durable.Where(f => f.Event == EventTypes.TaskCompleted)
            .Select(f => f.Data.GetProperty("subtaskId").GetString()).ToList();
        Assert.Equal("C", completedOrder[^1]);

        var job = await _client.GetJobAsync(created.Id);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.All(job.Subtasks, s => Assert.Equal(SubtaskStatus.Succeeded, s.Status));
        Assert.Equal(["A", "B", "C"], job.CompletedSubtasks);
        Assert.True(job.Tokens.OutputTokens > 20);
        Assert.Equal(1, Lead.Calls);

        var git = new WorktreeManager(repo.Git);
        foreach (var id in new[] { "A", "B", "C" })
            Assert.True(await git.BranchExistsAsync(repo.Path, JobScheduler.BranchName(created.Id, id)), $"branch of {id}");
        var cFiles = await repo.Git.RunCheckedAsync(repo.Path, ["ls-tree", "-r", "--name-only", JobScheduler.BranchName(created.Id, "C")]);
        Assert.Contains("a.txt", cFiles);
        Assert.Contains("b.txt", cFiles);
        Assert.Contains("c.txt", cFiles);
        Assert.False(File.Exists(Path.Combine(repo.Path, "a.txt")));

        // Resuming from a global id replays only the later durable events and then ends.
        var resumeFrom = ids[ids.Count / 2];
        var resumed = await _client.ReadJobEventsAsync(created.Id, resumeFrom);
        Assert.Equal(ids.Where(i => i > resumeFrom), resumed.Where(f => f.Id is not null).Select(f => long.Parse(f.Id!)));
    }

    [Fact]
    public async Task Invalid_plan_twice_is_rejected_and_fails_the_job()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Lead.Enqueue(P(S("A", "not-allowed")));
        Lead.Enqueue(new Plan([]));

        var created = await CreateJobAsync(repo.Path, ["fake"]);
        var frames = await _client.ReadJobEventsAsync(created.Id);

        Assert.Equal(
        [
            JobEventTypes.JobAccepted, JobEventTypes.JobCreated, JobEventTypes.PlanRequested, JobEventTypes.PlanRequested,
            JobEventTypes.PlanRejected, JobEventTypes.JobFailed,
        ], frames.DurableTypes());
        Assert.Equal(2, Lead.Calls);
        Assert.Null(Lead.Requests[0].PreviousError);
        Assert.Contains("not-allowed", Lead.Requests[1].PreviousError);

        var job = await _client.GetJobAsync(created.Id);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.StartsWith("plan rejected:", job.Reason);
        Assert.Equal(2, job.PlanAttempts.Count);
        Assert.Equal(0.02m, job.LeadCostUsd);
        Assert.Null(job.Plan);
    }

    [Fact]
    public async Task Unreadable_then_valid_plan_succeeds_on_second_attempt()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Lead.EnqueueError("not json");
        Lead.Enqueue(P(S("A", "fake")));

        var created = await CreateJobAsync(repo.Path, ["fake"]);
        var frames = await _client.ReadJobEventsAsync(created.Id);

        Assert.Equal(2, frames.Count(f => f.Event == JobEventTypes.PlanRequested));
        Assert.Equal(2, Lead.Calls);
        Assert.Equal("not json", Lead.Requests[1].PreviousError);
        var planCreated = frames.Single(f => f.Event == JobEventTypes.PlanCreated).Data.GetProperty("payload");
        Assert.Equal(2, planCreated.GetProperty("attempt").GetInt32());
        Assert.Equal(2, planCreated.GetProperty("attempts").GetArrayLength());

        var job = await _client.GetJobAsync(created.Id);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal(2, job.PlanAttempts.Count);
        Assert.Equal(SubtaskStatus.Succeeded, Assert.Single(job.Subtasks).Status);
    }

    [Fact]
    public async Task Failing_subtask_skips_dependents_and_fails_the_job()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Lead.Enqueue(P(S("A", "fake-silent"), S("B", "fake", "A")));

        var created = await CreateJobAsync(repo.Path, ["fake", "fake-silent"], PassingBuild);
        var frames = await _client.ReadJobEventsAsync(created.Id);

        var skipped = frames.Single(f => f.Event == JobEventTypes.SubtaskSkipped).Data.GetProperty("payload");
        Assert.Equal("B", skipped.GetProperty("subtaskId").GetString());
        Assert.Equal("dependency A failed", skipped.GetProperty("reason").GetString());
        Assert.Equal(JobEventTypes.JobFailed, frames.Last(f => f.Id is not null).Event);

        var job = await _client.GetJobAsync(created.Id);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.StartsWith("subtask A failed:", job.Reason);
        Assert.Contains("completed: []", job.Reason);
        Assert.Equal(SubtaskStatus.Failed, job.Subtasks.Single(s => s.Id == "A").Status);
        var b = job.Subtasks.Single(s => s.Id == "B");
        Assert.Equal(SubtaskStatus.Skipped, b.Status);
        Assert.Null(b.TaskId);
    }

    [Fact]
    public async Task Cancelling_a_running_job_cancels_its_subtasks()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Lead.Enqueue(P(S("A", "fake-slow"), S("B", "fake", "A")));

        var created = await CreateJobAsync(repo.Path, ["fake", "fake-slow"]);
        await _client.WaitForJobAsync(created.Id, j => j.Subtasks.Any(s => s.Status == SubtaskStatus.Running));

        var cancel = await _client.PostAsync($"/jobs/{created.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);

        var job = await _client.WaitForJobTerminalAsync(created.Id);
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal(SubtaskStatus.Cancelled, job.Subtasks.Single(s => s.Id == "A").Status);
        Assert.Equal(SubtaskStatus.Skipped, job.Subtasks.Single(s => s.Id == "B").Status);
        var task = await _client.GetTaskAsync(job.Subtasks.Single(s => s.Id == "A").TaskId!);
        Assert.Equal("cancelled", task.Status);

        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsync($"/jobs/{created.Id}/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/jobs/nope/cancel", null)).StatusCode);
    }

    [Fact]
    public async Task Cancelling_a_running_job_leaves_no_worktree_and_no_capataz_branch()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Lead.Enqueue(P(S("A", "fake-slow"), S("B", "fake", "A")));

        var created = await CreateJobAsync(repo.Path, ["fake", "fake-slow"]);
        await _client.WaitForJobAsync(created.Id, j => j.Subtasks.Any(s => s.Status == SubtaskStatus.Running));
        Assert.Equal(HttpStatusCode.Accepted, (await _client.PostAsync($"/jobs/{created.Id}/cancel", null)).StatusCode);
        var job = await _client.WaitForJobTerminalAsync(created.Id);
        Assert.Equal(JobStatus.Cancelled, job.Status);

        // The cancelled task cleans up before its terminal event, which may land after the job's; wait a little for it.
        // The pooled read-only and verification worktrees are detached and outlive every job by design: only worktrees
        // on a branch, or under the task worktree folder, would be leaks.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        List<string> leakedWorktrees;
        string branches;
        while (true)
        {
            var worktreeList = await repo.Git.RunCheckedAsync(repo.Path, ["worktree", "list", "--porcelain"]);
            leakedWorktrees = worktreeList.Replace("\r", "").Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
                .Where(block => !block.Contains("branch refs/heads/main") && !block.Contains("\ndetached"))
                .ToList();
            branches = (await repo.Git.RunCheckedAsync(repo.Path, ["branch", "--list", "capataz/*"])).Trim();
            if ((leakedWorktrees.Count == 0 && branches.Length == 0) || DateTime.UtcNow > deadline)
                break;
            await Task.Delay(200);
        }

        Assert.Empty(leakedWorktrees);
        Assert.Equal("", branches);
        Assert.False(Directory.Exists(_factory.Paths.TaskWorktree(job.Subtasks.Single(s => s.Id == "A").TaskId!)));
    }

    [Fact]
    public async Task Cancelling_during_the_integration_leaves_no_integration_branch_and_no_worktree()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Lead.Enqueue(P(S("A", "fake-a"), S("B", "fake-b")));

        // Fast on each subtask (each has only its own file), slow on the integration commit, which has both.
        var slowOnIntegration = OperatingSystem.IsWindows()
            ? "if exist a.txt if exist b.txt ping -n 120 127.0.0.1 >nul"
            : "if [ -f a.txt ] && [ -f b.txt ]; then sleep 120; fi";
        var created = await CreateJobAsync(repo.Path, ["fake-a", "fake-b"], PassingBuild, testCommand: slowOnIntegration);
        await _client.WaitForJobAsync(created.Id, j => j.IntegrationBranch is not null);
        Assert.Equal(HttpStatusCode.Accepted, (await _client.PostAsync($"/jobs/{created.Id}/cancel", null)).StatusCode);
        var job = await _client.WaitForJobTerminalAsync(created.Id);
        Assert.Equal(JobStatus.Cancelled, job.Status);

        var integration = JobIntegrator.BranchName(created.Id);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        List<string> leakedWorktrees;
        string branches;
        while (true)
        {
            var worktreeList = await repo.Git.RunCheckedAsync(repo.Path, ["worktree", "list", "--porcelain"]);
            leakedWorktrees = worktreeList.Replace("\r", "").Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
                .Where(block => !block.Contains("branch refs/heads/main") && !block.Contains("\ndetached"))
                .ToList();
            branches = (await repo.Git.RunCheckedAsync(repo.Path, ["branch", "--list", integration])).Trim();
            if ((leakedWorktrees.Count == 0 && branches.Length == 0) || DateTime.UtcNow > deadline)
                break;
            await Task.Delay(200);
        }

        Assert.Empty(leakedWorktrees);
        Assert.Equal("", branches);
        // The completed subtask branches stay: a resume reuses them.
        Assert.NotEqual("", (await repo.Git.RunCheckedAsync(repo.Path, ["branch", "--list", JobScheduler.BranchName(created.Id, "A")])).Trim());
    }

    [Fact]
    public async Task An_approved_job_can_be_reviewed_and_a_failed_one_cannot()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Lead.Enqueue(P(S("A", "fake")));
        var created = await CreateJobAsync(repo.Path, ["fake"], PassingBuild);
        var job = await _client.WaitForJobTerminalAsync(created.Id);
        Assert.True(job.Status == JobStatus.Completed, job.Reason);

        var bad = await _client.PostAsJsonAsync($"/jobs/{created.Id}/review", new { verdict = "maybe" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.PostAsJsonAsync("/jobs/nope/review", new { verdict = "wrong" })).StatusCode);

        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync($"/jobs/{created.Id}/review", new { verdict = "certo" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync($"/jobs/{created.Id}/review", new { verdict = "wrong", note = "missed a case" })).StatusCode);
        var reviewed = await _client.WaitForJobAsync(created.Id, j => j.HumanReview is not null);
        Assert.Equal(ReviewVerdicts.Wrong, reviewed.HumanReview);
        var events = await _factory.Services.GetRequiredService<IEventStore>().ReadJobAsync(created.Id);
        Assert.Equal(new JobReviewed(ReviewVerdicts.Wrong, "missed a case"), events.Last(e => e.Type == JobEventTypes.JobReviewed).GetPayload<JobReviewed>());

        Lead.Enqueue(P(S("A", "fake-silent")));
        var failing = await CreateJobAsync(repo.Path, ["fake-silent"], PassingBuild);
        Assert.Equal(JobStatus.Failed, (await _client.WaitForJobTerminalAsync(failing.Id)).Status);
        Assert.Equal(HttpStatusCode.Conflict,
            (await _client.PostAsJsonAsync($"/jobs/{failing.Id}/review", new { verdict = "wrong" })).StatusCode);
    }

    [Fact]
    public async Task A_test_command_whose_program_is_missing_fails_before_the_lead()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Lead.Enqueue(P(S("A", "fake")));

        var created = await CreateJobAsync(repo.Path, ["fake"], testCommand: "capataz-no-such-tool-xyz test");
        var job = await _client.WaitForJobTerminalAsync(created.Id);

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal(JobRunner.CommandNotFound, job.FailureKind);
        Assert.Contains("capataz-no-such-tool-xyz", job.Reason);
        Assert.Equal(0, Lead.Calls);
        Assert.Null(job.Plan);
    }

    [Fact]
    public async Task A_worker_that_changes_ci_configuration_unasked_is_rejected()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Lead.Enqueue(P(S("A", "fake-ci")));

        var created = await CreateJobAsync(repo.Path, ["fake-ci"], PassingBuild);
        var job = await _client.WaitForJobTerminalAsync(created.Id);

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Contains("test tamper:", job.Reason);
        Assert.Contains("Jenkinsfile", job.Reason);
        var events = await _factory.Services.GetRequiredService<IEventStore>().ReadJobAsync(created.Id);
        Assert.Contains(events, e => e.Type == EventTypes.TestsGuarded);
    }

    [Fact]
    public async Task A_request_about_ci_may_change_ci_configuration()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Lead.Enqueue(P(S("A", "fake-ci")));

        var created = await CreateJobAsync(repo.Path, ["fake-ci"], PassingBuild, prompt: "Add a Jenkinsfile for the CI pipeline");
        var job = await _client.WaitForJobTerminalAsync(created.Id);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
    }

    [Fact]
    public async Task Cancelling_during_planning_cancels_the_job()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Lead.Delay = TimeSpan.FromMinutes(1);
        Lead.Enqueue(P(S("A", "fake")));

        var created = await CreateJobAsync(repo.Path, ["fake"]);
        await _client.WaitForJobAsync(created.Id, _ => Lead.Calls > 0);
        Assert.Equal(HttpStatusCode.Accepted, (await _client.PostAsync($"/jobs/{created.Id}/cancel", null)).StatusCode);

        var job = await _client.WaitForJobTerminalAsync(created.Id);
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Null(job.Plan);
    }

    [Fact]
    public async Task Invalid_requests_return_validation_problems()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var empty = await _client.PostAsJsonAsync("/jobs", new { });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        var errors = (await empty.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        Assert.True(errors.TryGetProperty("prompt", out _));
        Assert.False(errors.TryGetProperty("testCommand", out _)); // optional: without it the job ends unverified
        Assert.True(errors.TryGetProperty("repoPath", out _));

        var bad = await _client.PostAsJsonAsync("/jobs", new
        {
            repoPath = repo.Path,
            prompt = "x",
            testCommand = "t",
            allowedWorkers = new[] { "nope" },
            baseRef = "no-such-ref",
        });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        errors = (await bad.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        Assert.True(errors.TryGetProperty("allowedWorkers", out _));
        Assert.True(errors.TryGetProperty("baseRef", out _));

        var relative = await _client.PostAsJsonAsync("/jobs", new { repoPath = "relative/path", prompt = "x", testCommand = "t" });
        Assert.Equal(HttpStatusCode.BadRequest, relative.StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/jobs/nope")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/jobs/nope/events")).StatusCode);
        Assert.Equal(0, Lead.Calls);
    }

    private const string NeedsFixedFile = "git cat-file -e HEAD:fixed.txt";

    private static string[] Types(IEnumerable<TaskEvent> events) => events.Select(e => e.Type).ToArray();

    private async Task<List<TaskEvent>> JobEventsAsync(string jobId) =>
        (await _factory.Services.GetRequiredService<IEventStore>().ReadJobAsync(jobId)).Where(e => e.TaskId == jobId).ToList();

    private async Task<string> InterruptedJobAsync(string repo, string commit, string reason = "interrupted", string? kind = null)
    {
        var store = _factory.Services.GetRequiredService<IEventStore>();
        var jobId = Guid.CreateVersion7().ToString("N");
        var scope = new EventScope(jobId, null);
        await store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated(repo, "Build the thing", PassingBuild, null, ["fake-a", "fake-b"], "HEAD", commit, false), scope);
        await store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(reason, [], kind), scope);
        return jobId;
    }

    [Fact]
    public async Task Interrupted_job_is_resumed_in_the_same_job_and_completes()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var jobId = await InterruptedJobAsync(repo.Path, repo.InitialCommit);
        Lead.Enqueue(P(S("A", "fake-a"), S("B", "fake-b")));

        var response = await _client.PostAsync($"/jobs/{jobId}/resume", null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var job = await _client.WaitForJobAsync(jobId, j => j.IsTerminal && j.Status != JobStatus.Failed);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal(jobId, job.Id);
        Assert.NotNull(job.IntegrationBranch);
        var types = Types(await JobEventsAsync(jobId));
        Assert.Contains(JobEventTypes.JobResumed, types);
        Assert.Equal(JobEventTypes.JobCompleted, types[^1]);
    }

    [Fact]
    public async Task A_job_over_its_budget_or_unknown_is_not_resumed()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var failed = await InterruptedJobAsync(repo.Path, repo.InitialCommit, reason: "over budget", kind: "budget_exceeded");

        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsync($"/jobs/{failed}/resume", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/jobs/nope/resume", null)).StatusCode);
    }

    [Fact]
    public async Task Completed_job_exposes_integration_branch_diff_and_cost_by_role()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Lead.Enqueue(P(S("A", "fake-a"), S("B", "fake-b")));

        var created = await CreateJobAsync(repo.Path, ["fake-a", "fake-b"], PassingBuild);
        var frames = await _client.ReadJobEventsAsync(created.Id);
        var types = frames.DurableTypes().ToList();
        Assert.Contains(JobEventTypes.IntegrationStarted, types);
        Assert.Contains(JobEventTypes.JobVerifyStarted, types);
        Assert.Contains(JobEventTypes.JobVerifyFinished, types);
        Assert.Equal(JobEventTypes.JobCompleted, types[^1]);
        Assert.DoesNotContain(JobEventTypes.RepairStarted, types);

        var job = await _client.GetJobAsync(created.Id);
        var branch = JobIntegrator.BranchName(created.Id);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal(branch, job.IntegrationBranch);
        Assert.Equal($"git merge {branch}", job.SuggestedMergeCommand);
        Assert.Equal(await new WorktreeManager(repo.Git).ResolveCommitAsync(repo.Path, $"refs/heads/{branch}"), job.IntegrationCommit);
        Assert.Equal(0.01m, job.CostByRole.Lead);
        Assert.Equal(0m, job.CostByRole.Repair);
        Assert.Equal(0m, job.CostByRole.Escalation);
        Assert.Equal(job.EstimatedCostUsd, job.CostByRole.Lead + job.CostByRole.Workers + job.CostByRole.Escalation + job.CostByRole.Repair);

        // The user's branch is untouched; the delivery is the integration branch.
        Assert.Equal(repo.InitialCommit, await new WorktreeManager(repo.Git).ResolveCommitAsync(repo.Path, "refs/heads/main"));

        var diff = await _client.GetAsync($"/jobs/{created.Id}/diff");
        Assert.Equal(HttpStatusCode.OK, diff.StatusCode);
        Assert.Equal("text/plain", diff.Content.Headers.ContentType?.MediaType);
        var text = await diff.Content.ReadAsStringAsync();
        Assert.Contains("a.txt", text);
        Assert.Contains("b.txt", text);
    }

    [Fact]
    public async Task Failing_job_test_is_repaired_at_rung_1_by_the_same_worker()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Lead.Enqueue(P(S("A", "fake-fix")));

        var created = await CreateJobAsync(repo.Path, ["fake-fix"], PassingBuild, testCommand: NeedsFixedFile);
        await _client.ReadJobEventsAsync(created.Id);

        var job = await _client.GetJobAsync(created.Id);
        Assert.Equal(JobStatus.Completed, job.Status);
        var events = await JobEventsAsync(created.Id);
        var started = Assert.Single(events, e => e.Type == JobEventTypes.RepairStarted).GetPayload<RepairStarted>();
        Assert.Equal(("integration", 1, "fake-fix", "test_failed"), (started.Target, started.Rung, started.Worker, started.Trigger));
        Assert.True(Assert.Single(events, e => e.Type == JobEventTypes.RepairFinished).GetPayload<RepairFinished>().Succeeded);
        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.EscalationStarted);
        Assert.Equal(0, _factory.Escalation.Calls);
        Assert.Equal(2, _factory.FixWorker.Calls);
        Assert.Equal(0.05m, job.CostByRole.Repair);
        Assert.Equal(0m, job.CostByRole.Escalation);
        Assert.Contains("fixed.txt", await _client.GetJobDiffAsync(created.Id));
    }

    [Fact]
    public async Task Failing_job_test_is_repaired_only_at_rung_2_by_the_escalation_worker()
    {
        using var repo = await TempGitRepo.CreateAsync();
        _factory.Escalation.Reset(_ => "fixed.txt");
        Lead.Enqueue(P(S("A", "fake-stubborn")));

        var created = await CreateJobAsync(repo.Path, ["fake-stubborn"], PassingBuild, testCommand: NeedsFixedFile);
        await _client.ReadJobEventsAsync(created.Id);

        var job = await _client.GetJobAsync(created.Id);
        Assert.Equal(JobStatus.Completed, job.Status);
        var events = await JobEventsAsync(created.Id);
        var repairs = events.Where(e => e.Type == JobEventTypes.RepairStarted).Select(e => e.GetPayload<RepairStarted>()).ToList();
        Assert.Equal([1, 2], repairs.Select(r => r.Rung));
        Assert.Equal(["fake-stubborn", "claude"], repairs.Select(r => r.Worker));
        var escalation = Assert.Single(events, e => e.Type == JobEventTypes.EscalationStarted).GetPayload<EscalationStarted>();
        Assert.Equal((1, 2, "claude"), (escalation.FromRung, escalation.ToRung, escalation.Worker));
        Assert.Equal(1, _factory.Escalation.Calls);
        Assert.Equal(0.05m, job.CostByRole.Repair);
        Assert.Equal(0.05m, job.CostByRole.Escalation);
        Assert.Contains("fixed.txt", await _client.GetJobDiffAsync(created.Id));
    }

    [Fact]
    public async Task Unrepairable_job_fails_with_needs_human_and_keeps_all_branches()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Lead.Enqueue(P(S("A", "fake-stubborn")));

        var created = await CreateJobAsync(repo.Path, ["fake-stubborn"], PassingBuild, testCommand: NeedsFixedFile);
        var frames = await _client.ReadJobEventsAsync(created.Id);
        Assert.Equal(JobEventTypes.JobFailed, frames.Last(f => f.Id is not null).Event);

        var job = await _client.GetJobAsync(created.Id);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal("needs_human", job.Reason);
        Assert.Equal("needs_human", job.FailureKind);
        Assert.NotEmpty(job.LastTestOutput);
        Assert.Null(job.SuggestedMergeCommand);
        Assert.Equal(["A"], job.CompletedSubtasks);
        Assert.Equal(1, _factory.Escalation.Calls);

        var git = new WorktreeManager(repo.Git);
        Assert.True(await git.BranchExistsAsync(repo.Path, JobScheduler.BranchName(created.Id, "A")));
        Assert.True(await git.BranchExistsAsync(repo.Path, JobIntegrator.BranchName(created.Id)));
        Assert.Equal(repo.InitialCommit, await git.ResolveCommitAsync(repo.Path, "refs/heads/main"));
        // The preserved integration branch can still be inspected.
        Assert.Contains("a.txt", await _client.GetJobDiffAsync(created.Id));
    }

    [Fact]
    public async Task Failing_subtask_build_is_repaired_by_the_escalation_worker()
    {
        using var repo = await TempGitRepo.CreateAsync();
        _factory.Escalation.Reset(_ => "fixed.txt");
        Lead.Enqueue(P(S("A", "fake-silent")));

        var created = await CreateJobAsync(repo.Path, ["fake-silent"], NeedsFixedFile);
        await _client.ReadJobEventsAsync(created.Id);

        var job = await _client.GetJobAsync(created.Id);
        Assert.Equal(JobStatus.Completed, job.Status);
        var events = await JobEventsAsync(created.Id);
        var repairs = events.Where(e => e.Type == JobEventTypes.RepairStarted).ToList();
        Assert.Equal(2, repairs.Count);
        Assert.All(repairs, e => Assert.Equal("A", e.SubtaskId));
        Assert.Equal("subtask:A", repairs[0].GetPayload<RepairStarted>().Target);
    }

    [Fact]
    public async Task Diff_endpoint_distinguishes_unknown_running_and_finished_jobs()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/jobs/nope/diff")).StatusCode);

        Lead.Enqueue(P(S("A", "fake-slow")));
        var created = await CreateJobAsync(repo.Path, ["fake-slow"]);
        await _client.WaitForJobAsync(created.Id, j => j.Subtasks.Any(s => s.Status == SubtaskStatus.Running));
        Assert.Equal(HttpStatusCode.Conflict, (await _client.GetAsync($"/jobs/{created.Id}/diff")).StatusCode);

        await _client.PostAsync($"/jobs/{created.Id}/cancel", null);
        await _client.WaitForJobTerminalAsync(created.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/jobs/{created.Id}/diff")).StatusCode);
    }

    [Fact]
    public async Task Standalone_tasks_still_work_next_to_jobs()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var created = await _client.CreateTaskAsync(repo.Path, "fake", "git cat-file -e HEAD:FAKE_WORKER.txt");
        var frames = await _client.ReadEventsAsync(created.Id);
        Assert.Equal(ApiExtensions.HappyPath, frames.DurableTypes());
        Assert.Equal("approved", (await _client.GetTaskAsync(created.Id)).Status);

        // A task id is not a job.
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/jobs/{created.Id}")).StatusCode);
    }
}
