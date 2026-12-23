using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>Jobs whose caller already decided: its own plan, or the files and decisions of a run without one.</summary>
public class CallerPlanTests : IClassFixture<CallerPlanTests.Host>
{
    public sealed class Host : IDisposable
    {
        public CapatazFactory Factory { get; } = new();
        public HttpClient Client { get; }
        public Host() => Client = Factory.CreateClient();
        public void Dispose() => Factory.Dispose();
    }

    private sealed class DirectRouter : IRouter
    {
        public Task<RouteDecision> DecideAsync(RouteRequest request, CancellationToken ct) =>
            Task.FromResult(new RouteDecision(false, "fake-a", null, null, false, "reason", "haiku"));
    }

    private const string PassingBuild = "exit 0";

    private readonly CapatazFactory _factory;
    private readonly HttpClient _client;

    public CallerPlanTests(Host host)
    {
        _factory = host.Factory;
        _client = host.Client;
        _factory.Lead.Reset();
        _factory.ResetWorkers();
    }

    private JobService Service => _factory.Services.GetRequiredService<JobService>();

    [Fact]
    public void A_run_without_a_plan_writes_the_request_once()
    {
        SubtaskRunRequest Request(bool wholeJob) => new(
            "job", new Subtask("main", "Title", "THE JOB", [], [], "done", "fake"), "repo", "THE JOB\n", "HEAD", "abc", "branch",
            [], null, 60, WholeJob: wholeJob);

        var whole = SubtaskPrompt.Build(Request(true));
        Assert.Contains("## The request", whole);
        Assert.DoesNotContain("## Overall job", whole);
        Assert.DoesNotContain("## Your subtask", whole);
        Assert.Equal(whole.IndexOf("THE JOB", StringComparison.Ordinal), whole.LastIndexOf("THE JOB", StringComparison.Ordinal));

        Assert.Contains("## Your subtask: Title", SubtaskPrompt.Build(Request(false)));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_plan_of_the_caller_runs_without_the_lead_and_the_missing_worker_is_filled()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var created = await Service.CreateAsync(new CreateJobRequest(
            repo.Path, "Write two files", PassingBuild, PassingBuild, ["fake-a"], null, null,
            Plan: new CallerPlanRequest([
                new CallerSubtaskRequest("first", "Write b", "Create b.txt", ["b.txt"], Worker: "fake-b"),
                new CallerSubtaskRequest("second", "Write a", "Create a.txt", ["a.txt"]),
            ])));
        Assert.True(created.SkipPlan);
        Assert.False(created.EscalateOnFailure);
        await _client.ReadJobEventsAsync(created.Id);

        var job = await _client.GetJobAsync(created.Id);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal(0, _factory.Lead.Calls);
        Assert.Equal(["fake-a", "fake-b"], job.AllowedWorkers);
        Assert.Equal(["fake-b", "fake-a"], job.Plan!.Subtasks.Select(s => s.Worker));

        var events = await _factory.Services.GetRequiredService<IEventStore>().ReadJobAsync(created.Id);
        var plan = Assert.Single(events, e => e.Type == JobEventTypes.PlanCreated).GetPayload<PlanCreated>();
        Assert.Equal("caller", plan.Source);
        Assert.Equal(0, plan.Attempt);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_run_without_a_plan_carries_what_the_caller_decided()
    {
        using var repo = await TempGitRepo.CreateAsync();
        // Not in the base commit: the worker could not read it.
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "notes.md"), "not committed");

        var created = await Service.CreateAsync(new CreateJobRequest(
            repo.Path, "Create a.txt", PassingBuild, PassingBuild, ["fake-a"], null, null, SkipPlan: true,
            Files: ["./a.txt"], ContextFiles: ["notes.md", "README.md"], Decisions: ["Keep it short"], Acceptance: "a.txt exists"));
        await _client.ReadJobEventsAsync(created.Id);

        var job = await _client.GetJobAsync(created.Id);
        Assert.Equal(JobStatus.Completed, job.Status);
        var sub = Assert.Single(job.Plan!.Subtasks);
        Assert.Equal(["a.txt"], sub.Files);
        Assert.Equal(["README.md"], sub.ContextFiles);
        Assert.Equal(["Keep it short"], sub.Decisions);
        Assert.Equal("a.txt exists", sub.Acceptance);
    }

    [Fact]
    public async Task Unsafe_paths_loose_fields_and_broken_plans_are_refused()
    {
        async Task<IDictionary<string, string[]>> ErrorsAsync(CreateJobRequest request) =>
            (await Assert.ThrowsAsync<JobValidationException>(() => Service.CreateAsync(request))).Errors;
        // A relative folder: nothing here needs a repository.
        var request = new CreateJobRequest("nowhere", "Do it", null, null, null, null, null);

        var loose = await ErrorsAsync(request with { Files = ["src/../../x.cs"], Decisions = ["d"] });
        Assert.Contains("relative path", loose["files"][0]);
        Assert.Contains("skipPlan", loose["decisions"][0]);

        var unsafePlan = await ErrorsAsync(request with
        {
            Plan = new CallerPlanRequest([new CallerSubtaskRequest("A", "Title", "Do it", ["../x"])]),
        });
        Assert.Contains("../x", unsafePlan["plan"][0]);

        var cycle = await ErrorsAsync(request with
        {
            Plan = new CallerPlanRequest([
                new CallerSubtaskRequest("A", "Title A", "Do A", DependsOn: ["B"]),
                new CallerSubtaskRequest("B", "Title B", "Do B", DependsOn: ["A"]),
            ]),
        });
        Assert.Contains("cycle", cycle["plan"][0]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task An_ai_client_that_skips_the_plan_is_not_escalated_unless_it_asks()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var factory = new CapatazFactory();
        using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.Configure<CapatazOptions>(o =>
            {
                o.Router.Enabled = true;
                o.Router.Executable = "capataz-no-such-claude";
                o.Router.Advisor = "shadow";
            });
            services.AddSingleton<IRouter>(new DirectRouter());
        }));
        var client = host.CreateClient();
        var service = host.Services.GetRequiredService<JobService>();
        var request = new CreateJobRequest(repo.Path, "Build the thing", PassingBuild, PassingBuild, null, null, null, SkipPlan: true);

        var fromApi = await service.CreateAsync(request);
        var fromMcp = await service.CreateAsync(request with { Origin = new JobOrigin(JobOrigin.Mcp) });
        var asked = await service.CreateAsync(request with { Origin = new JobOrigin(JobOrigin.Mcp), EscalateOnFailure = true });

        Assert.True(fromApi.EscalateOnFailure);
        Assert.False(fromMcp.EscalateOnFailure);
        Assert.True(asked.EscalateOnFailure);
        foreach (var job in new[] { fromApi, fromMcp, asked })
            await client.WaitForJobTerminalAsync(job.Id);
    }
}
