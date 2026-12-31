using System.Net;
using Capataz.Cli;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary><c>capataz restart</c> and the pending-config line, against a fake server whose pid changes when it is replaced.</summary>
public class CliRestartTests
{
    private const string Pending = "restart pending";

    private readonly FakeCapatazHandler _server = new();
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();
    private string? _applyQuery;

    private CliRunner Runner(Func<CancellationToken, Task<bool>>? launcher = null) => new(_out, _err, new QuerySpy(this), launcher)
    {
        ReconnectDelay = TimeSpan.FromMilliseconds(5),
        RestartTimeout = TimeSpan.FromMilliseconds(300),
        ServerStartTimeout = TimeSpan.FromSeconds(5),
    };

    /// <summary>The fake routes by path only; this records the query of the apply call.</summary>
    private sealed class QuerySpy(CliRestartTests test) : DelegatingHandler(test._server)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/config/apply")
                test._applyQuery = request.RequestUri.Query;
            return base.SendAsync(request, cancellationToken);
        }
    }

    private static HttpResponseMessage Health(int pid, int running = 0, bool pending = false) => FakeCapatazHandler.Json(
        new { status = "ok", version = "1", pid, workingSetBytes = 1, runningJobs = running, configPendingRestart = pending });

    private static HttpResponseMessage Down() => new(HttpStatusCode.ServiceUnavailable);

    /// <summary>Answers /health with each response in turn, then keeps repeating the last one.</summary>
    private void HealthSequence(params Func<HttpResponseMessage>[] answers)
    {
        var next = 0;
        _server.Routes["GET health"] = _ => answers[Math.Min(next++, answers.Length - 1)]();
    }

    private void ApplyAnswers(string status, int running, HttpStatusCode code = HttpStatusCode.OK) =>
        _server.Routes["POST config/apply"] = _ => FakeCapatazHandler.Json(new { status, runningJobs = running }, code);

    [Fact]
    public async Task Restart_follows_the_switch_and_prints_the_new_pid()
    {
        HealthSequence(() => Health(10), () => Health(10), Down, () => Health(20));
        ApplyAnswers("restarting", 0);

        Assert.Equal(0, await Runner().RunAsync(["restart"], CancellationToken.None));

        Assert.Equal("?whenIdle=true", _applyQuery);
        Assert.Contains("pid 20", _out.ToString());
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Restart_waits_for_running_jobs_longer_than_the_switch_timeout_and_counts_them()
    {
        var since = DateTime.UtcNow;
        _server.Routes["GET health"] = _ => (DateTime.UtcNow - since).TotalMilliseconds switch
        {
            < 400 => Health(10, running: 2),
            < 800 => Health(10, running: 1),
            _ => Health(20),
        };
        ApplyAnswers("waiting", 2);

        Assert.Equal(0, await Runner().RunAsync(["restart", "--wait"], CancellationToken.None));

        var text = _out.ToString();
        Assert.Contains("2 running", text);
        Assert.Contains("1 running", text);
        Assert.Contains("pid 20", text);
    }

    [Fact]
    public async Task Restart_now_does_not_wait_and_warns_about_the_drain()
    {
        HealthSequence(() => Health(10, running: 1), Down, () => Health(20));
        ApplyAnswers("restarting", 1);

        Assert.Equal(0, await Runner().RunAsync(["restart", "--now"], CancellationToken.None));

        Assert.Equal("?whenIdle=false", _applyQuery);
        Assert.Contains("1 running job", _out.ToString());
        Assert.Contains("30 s", _out.ToString());
    }

    [Fact]
    public async Task Restart_reports_a_failed_launch()
    {
        HealthSequence(() => Health(10));
        ApplyAnswers("launch_failed", 0, HttpStatusCode.InternalServerError);

        Assert.Equal(1, await Runner().RunAsync(["restart"], CancellationToken.None));
        Assert.Contains("keeps running", _err.ToString());
    }

    [Fact]
    public async Task Restart_fails_when_the_old_server_never_leaves()
    {
        HealthSequence(() => Health(10));
        ApplyAnswers("restarting", 0);

        Assert.Equal(1, await Runner().RunAsync(["restart"], CancellationToken.None));
        Assert.Contains("pid 10", _err.ToString());
    }

    [Fact]
    public async Task Restart_starts_the_server_when_it_is_down()
    {
        var started = false;
        _server.Routes["GET health"] = _ => started ? Health(20) : Down();

        var code = await Runner(_ => Task.FromResult(started = true)).RunAsync(["restart"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("pid 20", _out.ToString());
        Assert.Null(_applyQuery);
    }

    [Fact]
    public async Task Restart_rejects_now_with_wait()
    {
        Assert.Equal(2, await Runner().RunAsync(["restart", "--now", "--wait"], CancellationToken.None));
        Assert.Empty(_server.Requests);
    }

    [Theory]
    [InlineData("status", true)]
    [InlineData("status", false)]
    [InlineData("doctor", true)]
    [InlineData("doctor", false)]
    [Trait("Category", "Slow")]
    public async Task Status_and_doctor_say_when_a_config_edit_waits_for_a_restart(string command, bool pending)
    {
        HealthSequence(() => Health(10, pending: pending));

        await Runner().RunAsync([command], CancellationToken.None);

        Assert.Equal(pending, _out.ToString().Contains(Pending));
        Assert.Equal(pending, _out.ToString().Contains("capataz restart"));
    }

    [Fact]
    public async Task Update_wait_stops_when_the_updater_cancels()
    {
        using var data = new TempDir();
        HealthSequence(() => Health(10));
        _server.Routes["POST admin/update"] = _ =>
        {
            File.WriteAllText(Path.Combine(data.Path, "update-status.json"), """{"phase":"cancelled","message":"1 job(s) em andamento"}""");
            return FakeCapatazHandler.Json(new { status = "updating", runningJobs = 0 });
        };
        var runner = new CliRunner(_out, _err, _server) { DataDirectory = data.Path };

        Assert.Equal(1, await runner.RunAsync(["update", "--wait"], CancellationToken.None));
        Assert.Contains("cancelled", _err.ToString());
    }

    [Fact]
    public async Task Update_wait_ignores_the_end_of_the_update_that_ran_just_before()
    {
        using var data = new TempDir();
        void Status(string phase, int pid) => File.WriteAllText(
            Path.Combine(data.Path, "update-status.json"), $$"""{"phase":"{{phase}}","message":"m","pid":{{pid}},"startedAt":"2026-12-31T10:00:00Z"}""");
        Status("done", 1);
        var asked = false;
        var polls = 0;
        _server.Routes["GET health"] = _ =>
        {
            if (asked && ++polls == 2) Status("failed", 2);
            return Health(10);
        };
        _server.Routes["POST admin/update"] = _ =>
        {
            asked = true;
            return FakeCapatazHandler.Json(new { status = "updating", runningJobs = 0 });
        };
        var runner = new CliRunner(_out, _err, _server) { DataDirectory = data.Path, ReconnectDelay = TimeSpan.FromMilliseconds(5) };

        Assert.Equal(1, await runner.RunAsync(["update", "--rollback", "--wait"], CancellationToken.None));
        Assert.DoesNotContain("done", _out.ToString());
    }
}
