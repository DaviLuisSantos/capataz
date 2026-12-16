using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>
/// The rule advisor on new jobs: recorded only (shadow), absent (off) or in the router's place (on); and the bandit,
/// recorded only (shadow) or picking the worker (bandit).
/// </summary>
public sealed class AdvisorShadowTests : IAsyncLifetime
{
    private const string Question = "What is pending in the system?";
    private const string BanditPick = "bandit-pick";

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
        private int _calls;

        public int Calls => _calls;

        public RouteRequest? Last { get; private set; }

        public Task<RouteDecision> DecideAsync(RouteRequest request, CancellationToken ct)
        {
            Last = request;
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new RouteDecision(true, "codex", null, "high", false, "reason", "haiku"));
        }
    }

    /// <summary>
    /// Past runs that leave the bandit a single choice: <see cref="BanditPick"/> always succeeded, and every other worker
    /// always failed. Subscription workers cost nothing per call, so the cost cannot rule them out: the repeated runs
    /// make the sampled success rates far enough apart that the failing ones practically never win a draw.
    /// </summary>
    private sealed class FakeArmStats(Func<IReadOnlyList<WorkerEntry>> workers) : IArmStatsSource
    {
        private const int RunsPerArm = 60;

        public Task<IReadOnlyList<ArmObservation>> ObservationsAsync(DateTimeOffset since, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ArmObservation>>(workers()
                .SelectMany(w => w.Models.DefaultIfEmpty<string?>(null).Select(m => (w.Name, Model: m)))
                .SelectMany(a => Enumerable.Range(0, RunsPerArm).Select(_ => new ArmObservation(
                    ArmIds.Of(a.Name, a.Model), a.Name, a.Model, "question", "",
                    Success: a.Name == BanditPick, CostUsd: a.Name == BanditPick ? 0m : 100m, DurationMs: 1000,
                    At: DateTimeOffset.UtcNow)))
                .ToList());
    }

    /// <summary>
    /// Adds the worker neither the router nor the rules pick, and makes the bandit choose it without exploring.
    /// </summary>
    private static void UseBanditPick(IServiceCollection services)
    {
        services.Configure<CapatazOptions>(o => o.Router.Bandit.ExploreFloor = 0);
        services.AddSingleton<IWorker>(new FakeWorker(
            new FakeWorkerOptions { Name = BanditPick, FileName = "pick.txt", MakeChanges = false }));
        services.AddSingleton<IArmStatsSource>(sp =>
            new FakeArmStats(() => sp.GetRequiredService<IWorkerCatalog>().All));
    }

    /// <summary>The server with the router on, the advisor in <paramref name="mode"/> and fake "dsh" and "codex".</summary>
    private HttpClient Start(string mode, Action<IServiceCollection>? configure = null)
    {
        _host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.Configure<CapatazOptions>(o =>
            {
                o.Router.Enabled = true;
                o.Router.Executable = "capataz-no-such-claude";
                o.Router.Advisor = mode;
                // The rule advisor doubles dsh's cost at peak hours; keep the advice independent of the clock.
                o.Dsh.Price.PeakMultiplier = 1m;
            });
            services.AddSingleton<IRouter>(_router);
            foreach (var name in new[] { "dsh", "codex" })
                services.AddSingleton<IWorker>(new FakeWorker(
                    new FakeWorkerOptions { Name = name, FileName = $"{name}.txt", MakeChanges = false }));
            configure?.Invoke(services);
        }));
        return _host.CreateClient();
    }

    private async Task<JobState> RunAsync(HttpClient client, object body)
    {
        var created = await client.CreateJobAsync(body);
        return await client.WaitForJobTerminalAsync(created.Id);
    }

    [Theory]
    [InlineData(true, "codex")] // dsh needs a plan, which costs it the lead
    [InlineData(false, null)]
    public async Task The_router_gets_the_worker_chosen_by_rule(bool workerByRules, string? expected)
    {
        var client = Start("off", services => services.Configure<CapatazOptions>(o => o.Router.WorkerByRules = workerByRules));

        await RunAsync(client, new { repoPath = _repo.Path, prompt = "Rename Foo to Bar in Slug.cs" });

        Assert.Equal(1, _router.Calls);
        Assert.Equal(expected, _router.Last!.RuleWorker);
    }

    // The fake router answers "question" to everything, as a weak model does when in doubt.
    [Fact]
    public async Task A_clear_order_to_change_is_not_run_as_a_question()
    {
        var client = Start("off");

        var job = await RunAsync(client, new { repoPath = _repo.Path, prompt = "crie o arquivo NOTAS.md com o conteudo: teste" });

        Assert.Equal(1, _router.Calls);
        Assert.False(job.Question);
        Assert.False(job.Decision!.Question);
        Assert.NotEqual("answer", job.Decision.Exit);
    }

    [Fact]
    public async Task A_question_asked_for_by_the_request_stays_one()
    {
        var client = Start("off");

        var job = await RunAsync(client, new { repoPath = _repo.Path, prompt = "crie o arquivo NOTAS.md", question = true });

        Assert.True(job.Question);
    }

    [Fact]
    public async Task Shadow_records_the_advice_and_keeps_the_decision_of_off()
    {
        var client = Start("off");
        var body = new { repoPath = _repo.Path, prompt = Question };

        var off = await RunAsync(client, body);
        _host!.Services.GetRequiredService<IOptions<CapatazOptions>>().Value.Router.Advisor = "shadow";
        var shadow = await RunAsync(client, body);

        Assert.Null(off.Advice);
        Assert.NotNull(shadow.Advice);
        Assert.Equal("answer", shadow.Advice.Exit);
        // Apart from the bandit's trace, which off does not have.
        Assert.Null(off.Decision!.Bandit);
        Assert.Equal(off.Decision, shadow.Decision! with { Bandit = null });
        Assert.Equal(off.AllowedWorkers, shadow.AllowedWorkers);
        Assert.Equal(2, _router.Calls);
    }

    [Fact]
    public async Task Shadow_records_the_bandit_trace_without_changing_the_worker()
    {
        var client = Start("shadow", UseBanditPick);

        var job = await RunAsync(client, new { repoPath = _repo.Path, prompt = Question });

        Assert.Equal("codex", job.Decision!.Worker);
        Assert.Equal(["codex"], job.AllowedWorkers);
        Assert.NotNull(job.Decision.Bandit);
        Assert.False(job.Decision.Bandit.Applied);
        Assert.Equal(BanditPick, job.Decision.Bandit.SuggestedArm);
    }

    [Fact]
    public async Task Bandit_replaces_the_worker_and_records_it_as_applied()
    {
        var client = Start("bandit", UseBanditPick);

        var job = await RunAsync(client, new { repoPath = _repo.Path, prompt = Question });

        Assert.True(job.Question);
        Assert.Equal(BanditPick, job.Decision!.Worker);
        Assert.Null(job.Decision.Model);
        Assert.Null(job.Decision.Effort);
        Assert.Equal([BanditPick], job.AllowedWorkers);
        Assert.NotNull(job.Decision.Bandit);
        Assert.True(job.Decision.Bandit.Applied);
        Assert.Equal(BanditPick, job.Decision.Bandit.SuggestedArm);
        Assert.Equal("question", job.Decision.Bandit.TaskKind);
    }

    [Fact]
    public async Task Shadow_also_advises_a_job_with_a_named_worker()
    {
        var client = Start("shadow");

        var job = await RunAsync(client,
            new { repoPath = _repo.Path, prompt = Question, question = true, skipPlan = true, allowedWorkers = new[] { "codex" } });

        Assert.Equal(0, _router.Calls);
        Assert.NotNull(job.Advice);
        Assert.Equal(["codex"], job.AllowedWorkers);
    }

    [Fact]
    public async Task On_uses_the_advice_without_calling_the_router()
    {
        var client = Start("on");

        var job = await RunAsync(client, new { repoPath = _repo.Path, prompt = Question });

        Assert.Equal(0, _router.Calls);
        Assert.NotNull(job.Advice);
        Assert.True(job.Question);
        Assert.Equal(RouteReasons.Advisor, job.Decision!.Source);
        Assert.Equal(RouteReasons.Advisor, job.Decision.Reason);
        Assert.Equal(job.Advice.Worker, job.Decision.Worker);
        Assert.Equal([job.Advice.Worker], job.AllowedWorkers);
    }

    [Fact]
    public async Task On_keeps_to_the_named_workers()
    {
        var client = Start("on");

        var job = await RunAsync(client,
            new { repoPath = _repo.Path, prompt = Question, allowedWorkers = new[] { "codex" } });

        Assert.Equal(0, _router.Calls);
        Assert.Equal("codex", job.Decision!.Worker);
        Assert.False(job.Decision.AutoWorkers);
        Assert.Equal(["codex"], job.AllowedWorkers);
    }
}
