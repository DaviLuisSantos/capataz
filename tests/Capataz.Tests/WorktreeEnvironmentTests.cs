using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Capataz.Core.Config;
using Capataz.Core.Git;
using Capataz.Core.Processes;
using Capataz.Core.Verification;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class WorktreeEnvironmentTests
{
    private static RepoConfig Config(Dictionary<string, string> environment, string? teardown = null) =>
        new(null, null, null, Environment: environment, TeardownCommand: teardown);

    [Fact]
    public async Task Each_worktree_has_its_own_values_until_it_is_closed()
    {
        using var one = new TempDir("capataz-env");
        using var two = new TempDir("capataz-env");
        var config = Config(new() { ["PORT"] = "{port}", ["API"] = "http://localhost:{port:api}/", ["DB"] = "app_{id}", ["CACHE"] = "{cache}" });

        var (a, b) = (WorktreeEnvironment.Open(one.Path, config)!, WorktreeEnvironment.Open(two.Path, config)!);

        foreach (var name in config.Environment!.Keys)
            Assert.NotEqual(a.Variables[name], b.Variables[name]);
        Assert.DoesNotContain(a.Variables["PORT"], a.Variables["API"]);
        Assert.Matches("^app_w[0-9a-f]{10}$", a.Variables["DB"]);
        Assert.True(Directory.Exists(a.Variables["CACHE"]));
        Assert.Contains($"PORT={a.Variables["PORT"]}", a.Note());
        Assert.Same(a.Variables, FolderEnvironment.For(Path.Combine(one.Path, "src", "app")));
        Assert.Null(WorktreeEnvironment.Open(one.Path, config));

        var db = a.Variables["DB"];
        await a.DisposeAsync();
        Assert.Null(FolderEnvironment.For(one.Path));
        await using var again = WorktreeEnvironment.Open(one.Path, config)!;
        Assert.Equal(db, again.Variables["DB"]);
        await b.DisposeAsync();
    }

    [Theory]
    [InlineData("ANTHROPIC_BASE_URL")]
    [InlineData("openai_api_key")]
    [InlineData("PATH")]
    [InlineData("A B")]
    public void A_variable_that_decides_what_a_worker_uses_is_refused(string name)
    {
        using var folder = new TempDir("capataz-env");

        Assert.Throws<InvalidDataException>(() => WorktreeEnvironment.Open(folder.Path, Config(new() { [name] = "x" })));
        Assert.Null(FolderEnvironment.For(folder.Path));
    }

    /// <summary>Each run prints its port and this test listens on it, as a service of the run would, while the other one is still on.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task Two_verifications_at_the_same_time_listen_on_their_own_ports()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-env");
        var (print, teardown) = OperatingSystem.IsWindows() ? ("echo port=%PORT%", "echo %PORT%>..\\closed-%PORT%") : ("echo port=$PORT", "echo $PORT > ../closed-$PORT");
        File.WriteAllText(Path.Combine(repo.Path, RepoConfig.FileName),
            System.Text.Json.JsonSerializer.Serialize(new { environment = new { PORT = "{port}" }, teardownCommand = teardown }));
        var services = new ConcurrentBag<TcpListener>();
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifier = new Verifier(new WorktreeManager(repo.Git, Build.Reaper())) { MaxConcurrentRuns = 0 };

        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(i => verifier.VerifyAsync(
            repo.Path, repo.InitialCommit, Path.Combine(data.Path, $"v{i}"), print, TestTimeouts.Flow,
            async line =>
            {
                if (!line.Text.StartsWith("port=", StringComparison.Ordinal))
                    return;
                var service = new TcpListener(IPAddress.Loopback, int.Parse(line.Text["port=".Length..]));
                service.Start();
                services.Add(service);
                if (services.Count == 2)
                    both.SetResult();
                await both.Task.WaitAsync(TestTimeouts.Flow);
            }, CancellationToken.None)));

        Assert.All(results, r => Assert.True(r.Passed, string.Join('\n', r.OutputTail)));
        Assert.Equal(services.Select(s => $"closed-{((IPEndPoint)s.LocalEndpoint).Port}").Order(),
            Directory.GetFiles(data.Path, "closed-*").Select(Path.GetFileName).Order());
        foreach (var service in services)
            service.Dispose();
    }
}
