using System.Net;
using System.Text.Json;
using Capataz.Cli;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class CliRaceReproArgsTests : IAsyncLifetime
{
    private TempGitRepo _repo = null!;

    public async Task InitializeAsync() => _repo = await TempGitRepo.CreateAsync();

    public Task DisposeAsync()
    {
        _repo.Dispose();
        return Task.CompletedTask;
    }

    private (CliRunner Runner, FakeCapatazHandler Server, StringWriter Out, StringWriter Err) Setup()
    {
        var server = new FakeCapatazHandler();
        server.Routes["GET health"] = _ => FakeCapatazHandler.Json(new { status = "ok", version = "1", pid = 1, workingSetBytes = 1 });
        server.Routes["POST jobs"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job("job-1", JobStatus.Planning, terminal: false), HttpStatusCode.Accepted);
        server.Routes["GET jobs/job-1"] = _ => FakeCapatazHandler.Json(FakeCapatazHandler.Job("job-1", JobStatus.Completed));
        server.Routes["GET jobs/job-1/events"] = _ => FakeCapatazHandler.Sse(
            ("1", "job.created", new { baseRef = "HEAD" }),
            ("2", "race.started", new { contestants = new[] { new { subtaskId = "race-1", worker = "dsh", family = "deepseek" }, new { subtaskId = "race-2", worker = "claude", family = "claude" } } }),
            ("3", "race.finished", new { winner = "race-2", reason = "best ranked", entries = Array.Empty<object>(), discardedBranches = Array.Empty<string>() }),
            ("4", "job.repro", new { outcome = "reproduced", testFiles = Array.Empty<string>(), outputTail = Array.Empty<string>(), message = "test fails on the base" }),
            ("5", "job.completed", new { planOnly = false }));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runner = new CliRunner(stdout, stderr, server)
        {
            WorkingDirectory = _repo.Path,
            ReconnectDelay = TimeSpan.FromMilliseconds(10),
        };
        return (runner, server, stdout, stderr);
    }

    [Fact]
    public void Race_repro_and_no_repro_are_accepted_for_run_only()
    {
        var a = CliArgs.Parse(["run", "x", "--race", "3", "--repro"]);
        Assert.Null(a.Error);
        Assert.Equal("3", a.Get("race"));
        Assert.True(a.Has("repro"));
        Assert.True(CliArgs.Parse(["run", "x", "--no-repro"]).Has("no-repro"));
        Assert.NotNull(CliArgs.Parse(["chat", "--race", "2"]).Error);
        Assert.NotNull(CliArgs.Parse(["chat", "--repro"]).Error);
        Assert.NotNull(CliArgs.Parse(["list", "--no-repro"]).Error);
    }

    [Theory]
    [InlineData("--race", "2", "--plan-only", "--plan-only")]
    [InlineData("--race", "2", "--plan", "--plan")]
    [InlineData("--race", "2", "--question", "--question")]
    [InlineData("--race", "2", "--worker=dsh", "--worker")]
    [InlineData("--race", "2", "--model=opus", "--model")]
    [InlineData("--repro", "--no-repro", "--x", "--repro")]
    [InlineData("--repro", "--question", "--y", "--repro")]
    [InlineData("--race", "4", "--z", "--race")]
    public async Task Conflicting_options_are_refused_with_exit_2(string a, string b, string c, string expected)
    {
        var (runner, server, _, stderr) = Setup();
        var args = new List<string> { "run", "x", a, b };
        if (!c.StartsWith("--x") && !c.StartsWith("--y") && !c.StartsWith("--z"))
            args.Add(c);

        Assert.Equal(2, await runner.RunAsync([.. args], CancellationToken.None));
        Assert.Contains(expected, stderr.ToString());
        Assert.DoesNotContain(server.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Race_request_carries_race_and_drops_repo_workers_unless_explicit()
    {
        var (runner, server, stdout, _) = Setup();

        var code = await runner.RunAsync(["run", "x", "--race", "2", "--test", "true"], CancellationToken.None);

        Assert.Equal(0, code);
        var body = JsonDocument.Parse(server.BodyOf("POST", "jobs")!).RootElement;
        Assert.Equal(2, body.GetProperty("race").GetInt32());
        Assert.True(!body.TryGetProperty("allowedWorkers", out var aw) || aw.ValueKind == JsonValueKind.Null);
        Assert.False(body.TryGetProperty("reproTest", out var r) && r.ValueKind != JsonValueKind.Null);
        var text = stdout.ToString();
        Assert.Contains("race started: dsh (deepseek), claude (claude)", text);
        Assert.Contains("race finished: winner race-2", text);
        Assert.Contains("repro check: reproduced", text);
    }

    [Fact]
    public async Task Explicit_workers_are_forwarded_in_a_race()
    {
        var (runner, server, _, _) = Setup();

        await runner.RunAsync(["run", "x", "--race", "3", "--workers", "dsh,claude,codex", "--test", "true"], CancellationToken.None);

        var body = JsonDocument.Parse(server.BodyOf("POST", "jobs")!).RootElement;
        Assert.Equal(3, body.GetProperty("race").GetInt32());
        Assert.Equal(["dsh", "claude", "codex"], body.GetProperty("allowedWorkers").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    [Theory]
    [InlineData("--repro", true)]
    [InlineData("--no-repro", false)]
    public async Task Repro_flags_set_repro_test(string flag, bool expected)
    {
        var (runner, server, _, _) = Setup();

        await runner.RunAsync(["run", "x", flag, "--test", "true"], CancellationToken.None);

        var body = JsonDocument.Parse(server.BodyOf("POST", "jobs")!).RootElement;
        Assert.Equal(expected, body.GetProperty("reproTest").GetBoolean());
    }
}
