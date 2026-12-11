using System.Net.Http.Json;
using Capataz.Core;
using Capataz.Core.Api;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>How the server applies the routing decision to new, continued and escalated jobs.</summary>
public sealed class RoutingFlowTests : IAsyncLifetime
{
    private static readonly LeadUsage RoutingUsage = new(new TokenUsage(100, 0, 0, 20, 0), 0.01m, 5, "haiku", true);

    private readonly CapatazFactory _factory = new();
    private readonly FakeRouter _router = new();
    private WebApplicationFactory<Program>? _host;
    private TempGitRepo _repo = null!;

    public async Task InitializeAsync() => _repo = await TempGitRepo.CreateAsync();

    public Task DisposeAsync()
    {
        _host?.Dispose();
        _factory.Dispose();
        _repo.Dispose();
        return Task.CompletedTask;
    }

    private sealed class FakeRouter : IRouter
    {
        private readonly List<RouteRequest> _requests = [];

        public Func<RouteRequest, RouteDecision> Handler { get; set; } = _ => Route("dsh");

        public IReadOnlyList<RouteRequest> Requests
        {
            get { lock (_requests) return [.. _requests]; }
        }

        public Task<RouteDecision> DecideAsync(RouteRequest request, CancellationToken ct)
        {
            lock (_requests)
                _requests.Add(request);
            return Task.FromResult(Handler(request));
        }
    }

    private static RouteDecision Route(
        string worker, bool question = false, bool plan = false, string? model = null, string? effort = null) =>
        new(question, worker, model, effort, plan, "reason", "haiku", Usage: RoutingUsage);

    /// <summary>The names without the factory's "fake" workers, which the catalog also offers.</summary>
    private static IEnumerable<string> Real(IEnumerable<string> names) =>
        names.Where(n => !n.StartsWith("fake", StringComparison.Ordinal));

    private static IWorker Fake(string name, bool changes = true, string? message = null) =>
        new FakeWorker(new FakeWorkerOptions { Name = name, FileName = $"{name}.txt", MakeChanges = changes, FinalMessage = message });

    /// <summary>A worker that changes nothing and answers the n-th call with the n-th message (then the last one).</summary>
    private sealed class ScriptedAnswers(string name, params string[] messages) : IWorker
    {
        private int _calls;

        public string Name => name;

        public Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            var message = messages[Math.Min(Interlocked.Increment(ref _calls), messages.Length) - 1];
            return Task.FromResult(new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), message, false, false, TimeSpan.Zero, 0m));
        }
    }

    /// <summary>The server with the router on and fake "dsh" and "codex" workers.</summary>
    private HttpClient Start(bool fakeRouter = true, params IWorker[] extraWorkers)
    {
        _host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.Configure<CapatazOptions>(o =>
            {
                o.Router.Enabled = true;
                o.Router.Executable = "capataz-no-such-claude";
                // These flows exercise the router decision; the advisor has its own tests.
                o.Router.Advisor = "shadow";
            });
            if (fakeRouter)
                services.AddSingleton<IRouter>(_router);
            foreach (var worker in new[] { Fake("dsh"), Fake("codex") }.Concat(extraWorkers))
                services.AddSingleton(worker);
        }));
        return _host.CreateClient();
    }

    private async Task<JobState> RunAsync(HttpClient client, object body)
    {
        var created = await client.CreateJobAsync(body);
        return await client.WaitForJobTerminalAsync(created.Id);
    }

    [Fact]
    public async Task Router_fills_everything_for_a_bare_request_that_runs_directly()
    {
        _router.Handler = _ => Route("codex", effort: "high");
        var client = Start();

        var job = await RunAsync(client, new { repoPath = _repo.Path, prompt = "Add the thing" });

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal(["dsh", "gemini", "codex", "claude"], Real(Assert.Single(_router.Requests).Candidates));
        Assert.True(_router.Requests[0].AutoWorkers);
        Assert.Equal(["codex"], job.AllowedWorkers);
        Assert.True(job.SkipPlan);
        Assert.True(job.EscalateOnFailure);
        Assert.False(job.Question);
        Assert.Equal(("codex", (string?)null, "high"), (job.Decision!.Worker, job.Decision.Model, job.Decision.Effort));
        Assert.True(job.Decision.AutoWorkers);
        Assert.Equal(0.01m, job.LeadCostUsd);

        var summary = Assert.Single((await client.GetFromJsonAsync<List<JobSummary>>("/jobs", CapatazJson.Options))!);
        Assert.Equal("codex", summary.Decision!.Worker);
        Assert.False(summary.NoChanges);
    }

    [Fact]
    public async Task Routed_question_neither_plans_nor_escalates()
    {
        _router.Handler = _ => Route("dsh", question: true);
        var client = Start(extraWorkers: Fake("dsh", changes: false));

        var job = await RunAsync(client, new { repoPath = _repo.Path, prompt = "What is pending?", testCommand = "exit 1" });

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.True(job.Question);
        Assert.True(job.SkipPlan);
        Assert.False(job.EscalateOnFailure);
        Assert.Null(job.TestCommand);
        Assert.Equal(["dsh"], job.AllowedWorkers);
    }

    [Fact]
    public async Task Routed_plan_gives_the_lead_the_default_workers()
    {
        _router.Handler = _ => Route("codex", plan: true);
        _factory.Lead.Enqueue(new Plan([new Subtask("A", "A", "Do A", ["codex.txt"], [], "done", "codex")], "plan"));
        var client = Start();

        var job = await RunAsync(client, new { repoPath = _repo.Path, prompt = "Do the broad thing" });

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal(["dsh", "gemini", "codex"], Real(job.AllowedWorkers));
        Assert.False(job.SkipPlan);
        Assert.False(job.EscalateOnFailure);
        Assert.Equal(1, _factory.Lead.Calls);
    }

    [Fact]
    public async Task Asking_for_a_plan_overrides_a_routed_question_and_leaves_claude_out()
    {
        _router.Handler = _ => Route("dsh", question: true);
        _factory.Lead.Enqueue(new Plan([new Subtask("A", "A", "Do A", ["dsh.txt"], [], "done", "dsh")], "plan"));
        var client = Start();

        var job = await RunAsync(client, new { repoPath = _repo.Path, prompt = "Look at it", skipPlan = false });

        Assert.Equal(["dsh", "gemini", "codex"], Real(Assert.Single(_router.Requests).Candidates));
        Assert.False(job.Question);
        Assert.False(job.SkipPlan);
        Assert.True(job.Decision!.Plan);
        Assert.False(job.Decision.Question);
    }

    [Fact]
    public async Task Explicit_fields_win_over_the_router()
    {
        _router.Handler = _ => Route("codex", question: true, model: "sonnet", effort: "low");
        var client = Start();

        var job = await RunAsync(client, new
        {
            repoPath = _repo.Path, prompt = "Change it", question = false, allowedWorkers = new[] { "fake-a", "codex" },
            model = "my-model", effort = "high",
        });

        Assert.Equal(["fake-a", "codex"], Assert.Single(_router.Requests).Candidates);
        Assert.False(_router.Requests[0].AutoWorkers);
        Assert.False(job.Question);
        Assert.Equal(["fake-a", "codex"], job.AllowedWorkers);
        // A direct job runs on the first explicit worker, and the decision says so.
        Assert.Equal("fake-a", job.Decision!.Worker);
        Assert.Equal(("my-model", "high"), (job.Decision.Model, job.Decision.Effort));
        Assert.False(job.Decision.AutoWorkers);
    }

    [Fact]
    public async Task Router_is_not_asked_when_nothing_is_left_to_decide()
    {
        var client = Start();

        var full = await RunAsync(client, new
        {
            repoPath = _repo.Path, prompt = "Change it", question = false, skipPlan = true,
            allowedWorkers = new[] { "codex" }, effort = "low",
        });
        _factory.Lead.Enqueue(new Plan([new Subtask("A", "A", "Do A", ["dsh.txt"], [], "done", "dsh")], "plan"));
        var planOnly = await RunAsync(client, new { repoPath = _repo.Path, prompt = "Plan it", planOnly = true });

        Assert.Empty(_router.Requests);
        Assert.False(full.EscalateOnFailure);
        Assert.Equal(("codex", "low", "rules"), (full.Decision!.Worker, full.Decision.Effort, full.Decision.Source));
        Assert.Null(full.Decision.Usage);
        Assert.Null(planOnly.Decision);
    }

    [Fact]
    public async Task Router_refused_by_the_claude_budget_falls_back_to_a_dsh_question()
    {
        _factory.ConfigureBudget = b => b.ClaudeCallsPerDay = 0;
        var client = Start(fakeRouter: false);

        var job = await RunAsync(client, new { repoPath = _repo.Path, prompt = "Add the thing" });

        Assert.True(job.Question);
        Assert.Equal(["dsh"], job.AllowedWorkers);
        Assert.Equal("rules", job.Decision!.Source);
        Assert.Contains("budget_exceeded", job.Decision.Reason);
        Assert.Null(job.Decision.Usage);
    }

    [Fact]
    public async Task Escalation_of_a_routed_job_plans_with_the_default_workers_without_settings_or_usage()
    {
        _router.Handler = _ => Route("claude", model: "opus", effort: "high");
        _factory.Lead.Enqueue(new Plan([new Subtask("A", "A", "Do A", ["dsh.txt"], [], "done", "dsh")], "plan"));
        // Changes nothing and gives no answer, so the direct job fails.
        var client = Start(extraWorkers: Fake("claude", changes: false, message: ""));

        var failed = await RunAsync(client, new { repoPath = _repo.Path, prompt = "Fix the hard thing" });

        Assert.Equal(JobStatus.Failed, failed.Status);
        Assert.Equal(["claude"], failed.AllowedWorkers);
        Assert.NotNull(failed.EscalatedTo);
        var next = await client.WaitForJobTerminalAsync(failed.EscalatedTo!);
        Assert.Equal(["dsh", "gemini", "codex"], Real(next.AllowedWorkers));
        Assert.False(next.SkipPlan);
        Assert.Equal("dsh", next.Decision!.Worker);
        Assert.Null(next.Decision.Model);
        Assert.Null(next.Decision.Effort);
        Assert.Null(next.Decision.Usage);
        Assert.True(next.Decision.Plan);
        Assert.Single(_router.Requests);
    }

    [Fact]
    public async Task Job_without_changes_is_continued_like_a_question_and_routed_again()
    {
        // A change task that touches nothing now fails; only a question may end without changing files.
        _router.Handler = _ => Route("dsh", question: true);
        var client = Start(extraWorkers: Fake("dsh", changes: false));
        var first = await RunAsync(client, new { repoPath = _repo.Path, prompt = "Rename the thing" });
        Assert.True(first.Status == JobStatus.Completed && first.Question, first.Reason);

        _router.Handler = _ => Route("codex") with { Usage = null };
        var next = await RunAsync(client, new { prompt = "Then do it", continuesFrom = first.Id });

        Assert.True(next.Status == JobStatus.Completed, next.Reason);
        Assert.Equal(first.Id, next.ContinuesFrom);
        Assert.Equal("HEAD", next.BaseRef);
        Assert.Equal(["codex"], next.AllowedWorkers);
        Assert.Equal("Rename the thing", _router.Requests[1].PreviousPrompt);
        Assert.Null(next.Decision!.Usage);
    }

    [Fact]
    public async Task Continuation_gives_the_router_the_conversation_of_the_thread()
    {
        var client = Start(extraWorkers: Fake("dsh", changes: false, message: "Pending: item 64 and item 65."));
        _router.Handler = _ => Route("dsh", question: true);
        var first = await RunAsync(client, new { repoPath = _repo.Path, prompt = "What is pending?" });

        var next = await RunAsync(client, new { prompt = "Do it", continuesFrom = first.Id });

        Assert.Null(_router.Requests[0].Conversation);
        Assert.Contains("What is pending?", _router.Requests[1].Conversation);
        Assert.Contains("Pending: item 64 and item 65.", _router.Requests[1].Conversation);
        Assert.False(next.ContextCut);
        Assert.Null(next.Behind);
    }

    [Fact]
    public async Task Cut_conversation_and_remote_ahead_are_recorded_on_the_job_and_kept_when_it_escalates()
    {
        using var behind = await BehindRepo.CreateAsync();
        // The first call answers; the later ones change nothing and give no answer, so they fail.
        var client = Start(extraWorkers: new ScriptedAnswers("claude", new string('x', 500), ""));
        _host!.Services.GetRequiredService<IOptions<CapatazOptions>>().Value.ContextMaxChars = 100;
        _router.Handler = _ => Route("claude", question: true);
        var first = await RunAsync(client, new { repoPath = behind.Local.Path, prompt = "What is pending?" });
        Assert.False(first.ContextCut);

        _router.Handler = _ => Route("claude");
        _factory.Lead.Enqueue(new Plan([new Subtask("A", "A", "Do A", ["dsh.txt"], [], "done", "dsh")], "plan"));
        var failed = await RunAsync(client, new { prompt = "Do it", continuesFrom = first.Id });
        var escalated = await client.WaitForJobTerminalAsync(failed.EscalatedTo!);

        var warning = new RemoteBehind("origin/main", behind.RemoteCommit);
        Assert.Equal(warning, first.Behind);
        foreach (var job in new[] { failed, escalated })
        {
            Assert.True(job.ContextCut);
            Assert.Equal(warning, job.Behind);
        }
        var summary = (await client.GetFromJsonAsync<List<JobSummary>>("/jobs", CapatazJson.Options))!
            .Single(j => j.Id == escalated.Id);
        Assert.True(summary.ContextCut);
        Assert.Equal(warning, summary.Behind);
    }

    [Fact]
    public async Task Job_list_carries_what_a_partial_job_left_undone()
    {
        var client = Start(extraWorkers: Fake("dsh", message: "Done.\nSTATUS: partial - item 66"));

        var job = await RunAsync(client, new { repoPath = _repo.Path, prompt = "Do the list" });

        Assert.Contains("item 66", job.Partial);
        var summary = Assert.Single((await client.GetFromJsonAsync<List<JobSummary>>("/jobs", CapatazJson.Options))!);
        Assert.Equal(job.Partial, summary.Partial);
    }

    [Fact]
    public async Task Continuation_of_explicit_workers_keeps_them_fixed()
    {
        var client = Start();
        var first = await RunAsync(client, new { repoPath = _repo.Path, prompt = "Add the thing", allowedWorkers = new[] { "codex" } });

        var next = await RunAsync(client, new { prompt = "Add more", continuesFrom = first.Id });

        Assert.Equal(["codex"], _router.Requests[1].Candidates);
        Assert.False(_router.Requests[1].AutoWorkers);
        Assert.Equal(["codex"], next.AllowedWorkers);
    }

    [Fact]
    public async Task Continuation_does_not_inherit_a_routed_worker()
    {
        var client = Start();
        var first = await RunAsync(client, new { repoPath = _repo.Path, prompt = "Add the thing" });

        _router.Handler = _ => Route("codex");
        var next = await RunAsync(client, new { prompt = "Add more", continuesFrom = first.Id });

        Assert.Equal(["dsh", "gemini", "codex", "claude"], Real(_router.Requests[1].Candidates));
        Assert.Equal(["codex"], next.AllowedWorkers);
        Assert.Equal(first.IntegrationBranch, next.BaseRef);
    }
}
