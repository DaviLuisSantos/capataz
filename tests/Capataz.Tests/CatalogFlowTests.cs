using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>A worker declared only by configuration is routed to and delivers like a built-in one.</summary>
public sealed class CatalogFlowTests : IAsyncLifetime
{
    private readonly CapatazFactory _factory = new();
    private readonly TempDir _scripts = new("capataz-catalog");
    private WebApplicationFactory<Program>? _host;
    private TempGitRepo _repo = null!;

    public async Task InitializeAsync() => _repo = await TempGitRepo.CreateAsync();

    public Task DisposeAsync()
    {
        _host?.Dispose();
        _factory.Dispose();
        _repo.Dispose();
        _scripts.Dispose();
        return Task.CompletedTask;
    }

    private sealed class PickExtra : IRouter
    {
        public IReadOnlyList<string> Candidates { get; private set; } = [];

        public Task<RouteDecision> DecideAsync(RouteRequest request, CancellationToken ct)
        {
            Candidates = request.Candidates;
            return Task.FromResult(new RouteDecision(false, "extra", null, null, false, "reason", "haiku"));
        }
    }

    private string Script(string name, string windows, string unix)
    {
        if (OperatingSystem.IsWindows())
        {
            var batch = Path.Combine(_scripts.Path, name + ".cmd");
            File.WriteAllText(batch, "@echo off\r\n" + windows.Replace("\n", "\r\n") + "\r\n");
            return batch;
        }

        var shell = Path.Combine(_scripts.Path, name + ".sh");
        File.WriteAllText(shell, "#!/bin/sh\n" + unix + "\n");
        File.SetUnixFileMode(shell, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return shell;
    }

    /// <summary>The server with the router on and an "extra" worker that exists only in the configuration.</summary>
    private HttpClient Start(Action<IServiceCollection> configure, params (string Key, string Value)[] settings)
    {
        var worker = Script("extra",
            "more > nul\necho changed> extra.txt\necho Done.",
            "cat > /dev/null\necho changed > extra.txt\necho Done.");
        _host = _factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Capataz:Workers:extra:Command:Executable", worker);
            foreach (var (key, value) in settings)
                b.UseSetting(key, value);
            b.ConfigureTestServices(services =>
            {
                services.Configure<CapatazOptions>(o => o.Router.Enabled = true);
                configure(services);
            });
        });
        return _host.CreateClient();
    }

    private async Task<JobState> RunAsync(HttpClient client)
    {
        var created = await client.CreateJobAsync(new { repoPath = _repo.Path, prompt = "Add the thing" });
        return await client.WaitForJobTerminalAsync(created.Id);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_configured_worker_chosen_by_the_router_delivers_the_job()
    {
        var router = new PickExtra();
        var client = Start(services => services.AddSingleton<IRouter>(router));

        var job = await RunAsync(client);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Contains("extra", router.Candidates);
        Assert.Equal(["extra"], job.AllowedWorkers);
        Assert.Contains("extra.txt", await client.GetJobDiffAsync(job.Id));
    }
}
