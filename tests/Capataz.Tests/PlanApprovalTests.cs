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
    [Trait("Category", "Slow")]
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
    [Trait("Category", "Slow")]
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
}
