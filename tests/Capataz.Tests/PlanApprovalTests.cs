using System.Net;
using System.Net.Http.Json;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

public class PlanApprovalTests : IClassFixture<PlanApprovalTests.Host>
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

    public PlanApprovalTests(Host host)
    {
        _factory = host.Factory;
        _client = host.Client;
        Lead.Reset();
        _factory.ResetWorkers();
    }

    private static Subtask S(string id, string worker, params string[] dependsOn) =>
        new(id, $"Subtask {id}", $"Do {id}", [$"{id}.txt"], dependsOn, $"{id} exists", worker);

    private static Plan P(string summary, params Subtask[] subtasks) => new(subtasks, summary);

    private Task<JobState> CreatePlanOnlyJobAsync(string repo, string prompt = "Plan the thing") =>
        _client.CreateJobAsync(new
        {
            repoPath = repo,
            prompt,
            testCommand = PassingBuild,
            allowedWorkers = new[] { "fake" },
            planOnly = true,
        });

    [Fact]
    public async Task Executing_a_planned_job_runs_the_saved_plan_without_calling_the_lead_again()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Lead.Enqueue(P("First plan summary", S("A", "fake")));

        var created = await CreatePlanOnlyJobAsync(repo.Path);
        var planned = await _client.WaitForJobTerminalAsync(created.Id);
        Assert.Equal(JobStatus.Planned, planned.Status);
        Assert.True(planned.PlanOnly);
        Assert.Equal(1, Lead.Calls);

        var execResponse = await _client.PostAsync($"/jobs/{planned.Id}/execute", null);
        Assert.Equal(HttpStatusCode.Accepted, execResponse.StatusCode);

        var frames = await _client.ReadJobEventsAsync(planned.Id);
        Assert.Contains(JobEventTypes.PlanApproved, frames.DurableTypes());

        var completed = await _client.WaitForJobTerminalAsync(planned.Id);
        Assert.Equal(JobStatus.Completed, completed.Status);
        Assert.False(completed.PlanOnly);
        Assert.NotNull(completed.IntegrationBranch);
        Assert.Equal(1, Lead.Calls);
    }

    [Fact]
    public async Task Execute_returns_404_for_unknown_job_and_409_for_completed_job()
    {
        var unknown = await _client.PostAsync("/jobs/no-such-job/execute", null);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        using var repo = await TempGitRepo.CreateAsync();
        var completedCreated = await _client.CreateJobAsync(new
        {
            repoPath = repo.Path,
            prompt = "Build directly",
            testCommand = PassingBuild,
            allowedWorkers = new[] { "fake" },
            skipPlan = true,
        });
        await _client.ReadJobEventsAsync(completedCreated.Id);

        var conflict = await _client.PostAsync($"/jobs/{completedCreated.Id}/execute", null);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
    }

    [Fact]
    public async Task Continuing_a_planned_job_succeeds_and_passes_the_earlier_plan_in_conversation()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Lead.Enqueue(P("Split into two files cleanly", S("A", "fake")));
        Lead.Enqueue(P("Adjusted plan with B", S("B", "fake")));

        var firstCreated = await CreatePlanOnlyJobAsync(repo.Path, "Plan feature X");
        var planned = await _client.WaitForJobTerminalAsync(firstCreated.Id);
        Assert.Equal(JobStatus.Planned, planned.Status);

        var followUpResponse = await _client.PostAsJsonAsync("/jobs", new
        {
            prompt = "Change subtask A to B instead",
            continuesFrom = planned.Id,
            allowedWorkers = new[] { "fake" },
            planOnly = true,
        });
        Assert.Equal(HttpStatusCode.Accepted, followUpResponse.StatusCode);
        var followUp = (await followUpResponse.Content.ReadFromJsonAsync<JobState>(Capataz.Core.CapatazJson.Options))!;
        Assert.Equal(planned.Id, followUp.ContinuesFrom);
        await _client.WaitForJobTerminalAsync(followUp.Id);

        var store = _factory.Services.GetRequiredService<IEventStore>();
        var conv = await ConversationBuilder.BuildAsync(store, planned.Id, 20_000, CancellationToken.None);
        Assert.NotNull(conv);
        Assert.Contains("Earlier plan (not executed yet)", conv.Text);
        Assert.Contains("Split into two files cleanly", conv.Text);
        Assert.Contains("[A] Subtask A", conv.Text);
        Assert.Contains("Do A", conv.Text);
    }

    [Fact]
    public async Task Resuming_an_interrupted_job_after_plan_approval_completes_execution()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var store = _factory.Services.GetRequiredService<IEventStore>();
        var service = _factory.Services.GetRequiredService<JobService>();

        var plan = P("Planned before interruption", S("A", "fake"));
        var jobId = Guid.CreateVersion7().ToString("N");
        var created = new JobCreated(
            repo.Path,
            "Build interrupted after approval",
            PassingBuild,
            null,
            ["fake"],
            "HEAD",
            repo.InitialCommit,
            PlanOnly: true);

        await store.AppendAsync(jobId, JobEventTypes.JobCreated, created, new EventScope(jobId, null));
        await store.AppendAsync(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [], []), new EventScope(jobId, null));
        await store.AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(true, [], []), new EventScope(jobId, null));
        await store.AppendAsync(jobId, JobEventTypes.PlanApproved, new PlanApproved(), new EventScope(jobId, null));
        await store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(JobRunner.ShutdownReason, []), new EventScope(jobId, null));

        var resumed = await service.ResumeAsync(jobId);
        Assert.Equal(JobResumeStatus.Resumed, resumed.Status);

        var final = await _client.WaitForJobTerminalAsync(jobId);
        Assert.Equal(JobStatus.Completed, final.Status);
        Assert.False(final.PlanOnly);
        Assert.NotNull(final.IntegrationBranch);
        Assert.Equal(0, Lead.Calls);
    }
}
