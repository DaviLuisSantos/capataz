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
        public Host() => Client = Factory.CreateClient();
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
    }

    private static Subtask S(string id, string worker, params string[] dependsOn) =>
        new(id, $"Subtask {id}", $"Do {id}", [$"{id}.txt"], dependsOn, $"{id} exists", worker);

    private static Plan P(params Subtask[] subtasks) => new(subtasks, "A plan");

    private Task<JobState> CreateJobAsync(string repo, string[] workers, string? buildCommand = null, bool planOnly = false, string prompt = "Build the thing") =>
        _client.CreateJobAsync(new
        {
            repoPath = repo,
            prompt,
            testCommand = "dotnet test",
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
        Assert.Equal(JobStatus.Planning, created.Status);
        Assert.True(created.PlanOnly);

        var frames = await _client.ReadJobEventsAsync(created.Id);
        Assert.Equal(
            [JobEventTypes.JobCreated, JobEventTypes.PlanRequested, JobEventTypes.PlanCreated, JobEventTypes.JobCompleted],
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
            JobEventTypes.JobCreated, JobEventTypes.PlanRequested, JobEventTypes.PlanRequested,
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
        Lead.Enqueue(P(S("A", "fake-noop"), S("B", "fake", "A")));

        var created = await CreateJobAsync(repo.Path, ["fake", "fake-noop"], PassingBuild);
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
        Assert.True(errors.TryGetProperty("testCommand", out _));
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
