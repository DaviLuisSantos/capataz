using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>A worker whose quota is really spent is never an automatic choice; the request may still name it.</summary>
public sealed class QuotaFloorTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Sooner = DateTimeOffset.UtcNow.AddHours(3), Later = DateTimeOffset.UtcNow.AddDays(2);

    private readonly CapatazFactory _factory = new();
    private readonly Signals _signals = new();
    private readonly ScriptedWorker _codex = new("codex", n => $"codex{n}.txt");
    private readonly ScriptedWorker _claude = new("claude", n => $"claude{n}.txt");
    private readonly ScriptedWorker _free = new("fake-a", n => $"free{n}.txt");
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

    private sealed class Signals : IRouteSignals
    {
        public RouteSignals Value { get; set; } = RouteSignals.Empty;

        public Task<RouteSignals> GetAsync(string repoPath, CancellationToken ct) => Task.FromResult(Value);
    }

    private static QuotaSignal Used(string worker, double percent, DateTimeOffset? resetsAt = null) => new(worker, percent, "week", resetsAt);

    private static RouteSignals Quotas(params QuotaSignal[] quotas) => new(quotas, []);

    // ---- The catalog ----

    private Task<Eligibility> EligibleAsync(params string[] names) =>
        new WorkerCatalog(new WorkerRegistry([_codex, _claude, _free]), Options.Create(new CapatazOptions()), _signals)
            .EligibleAsync(names, forceClaude: false, CancellationToken.None);

    [Fact]
    public async Task Nobody_is_eligible_when_every_quota_is_spent()
    {
        _signals.Value = Quotas(Used("codex", 100), Used("claude", 90));

        var result = await EligibleAsync("codex", "claude");

        Assert.Empty(result.Eligible);
        Assert.Equal(
            [new WorkerExclusion("codex", WorkerExclusions.QuotaExhausted), new WorkerExclusion("claude", WorkerExclusions.QuotaExhausted)],
            result.Excluded);
        Assert.Equal(["codex", "claude"], result.Fallback(["codex", "claude"]));
        Assert.Equal(["fake-a"], result.Fallback(["codex", "fake-a"]));
    }

    [Fact]
    public async Task An_unknown_quota_is_used_only_when_nobody_else_is_left()
    {
        _signals.Value = new RouteSignals([Used("claude", 95)], [], ["codex"]);

        var withOther = await EligibleAsync("codex", "fake-a");
        Assert.Equal(["fake-a"], withOther.Eligible.Select(w => w.Name));
        Assert.Equal([new WorkerExclusion("codex", WorkerExclusions.QuotaUnknown)], withOther.Excluded);

        var alone = await EligibleAsync("codex", "claude");
        Assert.Equal(["codex"], alone.Eligible.Select(w => w.Name));
        Assert.Equal([new WorkerExclusion("claude", WorkerExclusions.QuotaExhausted)], alone.Excluded);
    }

    [Fact]
    public async Task A_spent_quota_is_reported_as_such_even_with_the_circuit_open()
    {
        var options = Options.Create(new CapatazOptions
        {
            CircuitBreaker = new CircuitBreakerOptions { Enabled = true, FailureThreshold = 1, CooldownSeconds = 300 },
        });
        var health = new WorkerHealthTracker(options);
        health.RecordFailure("codex", "worker timed out");
        _signals.Value = Quotas(Used("codex", 100));
        var catalog = new WorkerCatalog(new WorkerRegistry([_codex]), options, _signals, health: health);

        var result = await catalog.EligibleAsync(["codex"], forceClaude: false, CancellationToken.None);

        Assert.Equal([new WorkerExclusion("codex", WorkerExclusions.QuotaExhausted)], result.Excluded);
    }

    // ---- The jobs ----

    /// <summary>The server with only codex, claude and, with <paramref name="free"/>, a worker that has no quota.</summary>
    private HttpClient Start(bool free = true)
    {
        _host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.Configure<CapatazOptions>(o =>
            {
                // The rules decide alone, so no router model is ever called.
                o.Router.Enabled = true;
                o.Router.Advisor = "on";
                o.Gemini.Enabled = false;
                foreach (var name in new[]
                         {
                             "dsh", "fake", "fake-b", "fake-c", "fake-ci", "fake-delayed", "fake-fix", "fake-noop", "fake-partial",
                             "fake-silent", "fake-slow", "fake-stubborn",
                         })
                    o.Workers[name] = new WorkerEntryOptions { Enabled = false };
                if (!free)
                    o.Workers["fake-a"] = new WorkerEntryOptions { Enabled = false };
            });
            services.AddSingleton<IRouteSignals>(_signals);
            foreach (var worker in new IWorker[] { _codex, _claude, _free })
                services.AddSingleton(worker);
        }));
        return _host.CreateClient();
    }

    private static async Task<JobState> RunAsync(HttpClient client, object body)
    {
        var created = await client.CreateJobAsync(body);
        return await client.WaitForJobTerminalAsync(created.Id);
    }

    private static string Local(DateTimeOffset at) => at.ToLocalTime().ToString("dd/MM HH:mm");

    [Fact]
    public async Task An_automatic_job_fails_with_the_reasons_when_every_quota_is_spent()
    {
        _signals.Value = Quotas(Used("codex", 97.5, Later), Used("claude", 100, Sooner));
        var client = Start(free: false);

        var job = await RunAsync(client, new { repoPath = _repo.Path, prompt = "Add the thing" });

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.StartsWith("workers: ", job.Reason);
        Assert.Contains($"codex: cota esgotada (97.5% usado, renova em {Local(Later)})", job.Reason);
        Assert.Contains($"claude: cota esgotada (100% usado, renova em {Local(Sooner)})", job.Reason);
        Assert.Contains($"Próxima renovação: {Local(Sooner)}.", job.Reason);
        Assert.Equal((0, 0), (_codex.Calls, _claude.Calls));
        Assert.Empty(job.Subtasks);
    }

    [Fact]
    public async Task The_free_worker_takes_the_job_and_the_spent_one_is_recorded()
    {
        _signals.Value = Quotas(Used("codex", 95, Later), Used("claude", 20));
        var client = Start();

        var job = await RunAsync(client, new { repoPath = _repo.Path, prompt = "Add the thing" });

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal("fake-a", job.Decision!.Worker);
        Assert.Equal(["fake-a"], job.AllowedWorkers);
        Assert.Equal([new ExcludedWorker("codex", WorkerExclusions.QuotaExhausted, 95, Later)], job.Decision.Excluded);
        Assert.Equal((0, 1), (_codex.Calls, _free.Calls));
    }

    [Fact]
    public async Task A_planned_job_gets_only_workers_with_quota()
    {
        _signals.Value = Quotas(Used("codex", 95));
        _factory.Lead.Enqueue(new Plan([new Subtask("a", "A", "Do a", ["free1.txt"], [], "done", "fake-a")]));
        var client = Start();

        var job = await RunAsync(client, new { repoPath = _repo.Path, prompt = "Add the thing", skipPlan = false });

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal(["fake-a"], job.AllowedWorkers);
        Assert.Equal(["fake-a"], Assert.Single(_factory.Lead.Requests).AllowedWorkers);
    }

    [Fact]
    public async Task A_planned_job_fails_when_only_a_direct_worker_has_quota()
    {
        _signals.Value = Quotas(Used("codex", 95), Used("claude", 20));
        var client = Start(free: false);

        var job = await RunAsync(client, new { repoPath = _repo.Path, prompt = "Add the thing", skipPlan = false });

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Contains("codex: cota esgotada (95% usado)", job.Reason);
        Assert.Empty(_factory.Lead.Requests);
    }

    [Fact]
    public async Task A_named_worker_runs_even_with_its_quota_spent()
    {
        _signals.Value = Quotas(Used("codex", 100), Used("claude", 100));
        var client = Start();

        var job = await RunAsync(client, new { repoPath = _repo.Path, prompt = "Add the thing", allowedWorkers = new[] { "codex" } });

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal(["codex"], job.AllowedWorkers);
        Assert.Equal((1, 0), (_codex.Calls, _free.Calls));
        Assert.Null(job.Decision!.Excluded);
    }

    [Fact]
    public async Task A_continuation_leaves_the_worker_whose_quota_ran_out()
    {
        _signals.Value = Quotas(Used("codex", 10));
        var client = Start();
        var first = await RunAsync(client, new { repoPath = _repo.Path, prompt = "Add the thing" });
        Assert.True(first.Status == JobStatus.Completed, first.Reason);
        Assert.Equal(["codex"], first.AllowedWorkers);

        _signals.Value = Quotas(Used("codex", 100));
        var next = await RunAsync(client, new { prompt = "Add more", continuesFrom = first.Id });

        Assert.True(next.Status == JobStatus.Completed, next.Reason);
        Assert.Equal(["fake-a"], next.AllowedWorkers);
        Assert.Equal((1, 1), (_codex.Calls, _free.Calls));
    }
}
