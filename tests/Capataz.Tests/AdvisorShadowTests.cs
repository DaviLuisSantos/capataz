using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>The rule advisor on new jobs: recorded only (shadow), absent (off) or in the router's place (on).</summary>
public sealed class AdvisorShadowTests : IAsyncLifetime
{
    private const string Question = "What is pending in the system?";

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

        public Task<RouteDecision> DecideAsync(RouteRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new RouteDecision(true, "codex", null, "high", false, "reason", "haiku"));
        }
    }

    /// <summary>The server with the router on, the advisor in <paramref name="mode"/> and fake "dsh" and "codex".</summary>
    private HttpClient Start(string mode)
    {
        _host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.Configure<CapatazOptions>(o =>
            {
                o.Router.Enabled = true;
                o.Router.Executable = "capataz-no-such-claude";
                o.Router.Advisor = mode;
            });
            services.AddSingleton<IRouter>(_router);
            foreach (var name in new[] { "dsh", "codex" })
                services.AddSingleton<IWorker>(new FakeWorker(
                    new FakeWorkerOptions { Name = name, FileName = $"{name}.txt", MakeChanges = false }));
        }));
        return _host.CreateClient();
    }

    private async Task<JobState> RunAsync(HttpClient client, object body)
    {
        var created = await client.CreateJobAsync(body);
        return await client.WaitForJobTerminalAsync(created.Id);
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
        Assert.Equal(off.Decision, shadow.Decision);
        Assert.Equal(off.AllowedWorkers, shadow.AllowedWorkers);
        Assert.Equal(2, _router.Calls);
    }

    [Fact]
    public async Task Shadow_also_advises_a_job_with_a_named_worker()
    {
        var client = Start("shadow");

        var job = await RunAsync(client,
            new { repoPath = _repo.Path, prompt = Question, question = true, skipPlan = true, allowedWorkers = new[] { "codex" } });

        Assert.Equal(0, _router.Calls);
        Assert.NotNull(job.Advice);
        // The advice does not follow the named worker.
        Assert.NotEqual("codex", job.Advice.Worker);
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
