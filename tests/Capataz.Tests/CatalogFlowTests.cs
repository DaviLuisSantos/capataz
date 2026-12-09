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

    [Fact]
    public async Task A_worker_without_executable_never_reaches_the_router_prompt()
    {
        var answer = JsonSerializer.Serialize(new
        {
            type = "result",
            is_error = false,
            usage = new { input_tokens = 10, output_tokens = 5 },
            structured_output = new { question = false, worker = "extra", plan = false, confident = true, reason = "because" },
        });
        await File.WriteAllTextAsync(Path.Combine(_scripts.Path, "out.json"), answer);
        var claude = Script("fake-claude",
            "echo %*> \"%~dp0args.txt\"\nmore > \"%~dp0stdin.txt\"\ntype \"%~dp0out.json\"",
            "d=$(dirname \"$0\")\necho \"$@\" > \"$d/args.txt\"\ncat > \"$d/stdin.txt\"\ncat \"$d/out.json\"");
        var client = Start(
            // The model picks the worker here, so the prompt lists every candidate.
            services => services.Configure<CapatazOptions>(o => { o.Router.Executable = claude; o.Router.WorkerByRules = false; }),
            ("Capataz:Workers:ghost:Command:Executable", "capataz-no-such-cli"));

        var job = await RunAsync(client);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal("haiku", job.Decision!.Source);
        Assert.Equal(["extra"], job.AllowedWorkers);
        var prompt = await File.ReadAllTextAsync(Path.Combine(_scripts.Path, "stdin.txt"));
        Assert.Contains("- extra: another worker.", prompt);
        Assert.DoesNotContain("ghost", prompt);
        Assert.DoesNotContain("ghost", await File.ReadAllTextAsync(Path.Combine(_scripts.Path, "args.txt")));
    }
}
