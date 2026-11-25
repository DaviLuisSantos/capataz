using System.Net;
using System.Text.Json;
using Capataz.Cli;
using Capataz.Core.Api;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>The interactive CLI session, driven through a redirected stdin and an in-memory server.</summary>
public class InteractiveSessionTests : IAsyncLifetime
{
    private TempGitRepo _repo = null!;

    public async Task InitializeAsync() => _repo = await TempGitRepo.CreateAsync();

    public Task DisposeAsync()
    {
        _repo.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>Every POST /jobs creates job-1, job-2, ... which all finish with <paramref name="finalStatus"/>.</summary>
    private (CliRunner Runner, FakeCapatazHandler Server, StringWriter Out, StringWriter Err) Setup(
        string input, JobStatus finalStatus = JobStatus.Completed)
    {
        var server = new FakeCapatazHandler();
        var created = 0;
        server.Routes["GET health"] = _ => FakeCapatazHandler.Json(new { status = "ok", version = "1", pid = 1, workingSetBytes = 1 });
        server.Routes["POST jobs"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job($"job-{++created}", JobStatus.Planning, terminal: false), HttpStatusCode.Accepted);
        foreach (var id in new[] { "job-1", "job-2", "job-3" })
        {
            var jobId = id;
            server.Routes[$"GET jobs/{jobId}"] = _ => FakeCapatazHandler.Json(FakeCapatazHandler.Job(jobId, finalStatus));
            server.Routes[$"GET jobs/{jobId}/events"] = _ => FakeCapatazHandler.Sse(
                ("1", "job.created", new { baseRef = "HEAD" }),
                ("2", "plan.requested", new { attempt = 1 }),
                ("3", finalStatus == JobStatus.Failed ? "job.failed" : "job.completed", new { planOnly = false, reason = "tests failed" }));
        }

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runner = new CliRunner(stdout, stderr, server)
        {
            WorkingDirectory = _repo.Path,
            Input = new StringReader(input),
            ReconnectDelay = TimeSpan.FromMilliseconds(10),
            ServerStartTimeout = TimeSpan.FromSeconds(10),
        };
        return (runner, server, stdout, stderr);
    }

    private static List<JsonDocument> JobPosts(FakeCapatazHandler server) =>
        server.Requests.Where(r => r.Method == HttpMethod.Post && r.Path == "jobs")
            .Select(r => JsonDocument.Parse(r.Body)).ToList();

    [Fact]
    public async Task A_request_creates_a_job_and_prints_the_outcome()
    {
        var (runner, server, stdout, _) = Setup("add a version flag\n/sair\n");

        var code = await runner.RunAsync(["chat", "--test", "run-tests"], CancellationToken.None);

        Assert.Equal(0, code);
        var posts = JobPosts(server);
        var body = Assert.Single(posts).RootElement;
        Assert.Equal("add a version flag", body.GetProperty("prompt").GetString());
        Assert.Equal("run-tests", body.GetProperty("testCommand").GetString());
        Assert.Equal(Path.GetFullPath(_repo.Path), Path.GetFullPath(body.GetProperty("repoPath").GetString()!));
        Assert.False(body.TryGetProperty("continuesFrom", out _));
        var text = stdout.ToString();
        Assert.Contains("Capataz - sessao interativa", text);
        Assert.Contains("Job job-1 criado.", text);
        Assert.Contains("job completed", text);
        Assert.Contains("Job job-1: completed", text);
        Assert.Contains("git merge capataz/job-1", text);
    }

    [Fact]
    public async Task The_second_request_continues_the_delivered_job()
    {
        var (runner, server, stdout, _) = Setup("first\nsecond\n/sair\n");

        await runner.RunAsync(["chat"], CancellationToken.None);

        var posts = JobPosts(server);
        Assert.Equal(2, posts.Count);
        var second = posts[1].RootElement;
        Assert.Equal("job-1", second.GetProperty("continuesFrom").GetString());
        Assert.Equal("second", second.GetProperty("prompt").GetString());
        Assert.False(second.TryGetProperty("repoPath", out _));
        Assert.Contains("Job job-2 criado (continua job-1).", stdout.ToString());
    }

    [Fact]
    public async Task Novo_starts_a_fresh_conversation()
    {
        var (runner, server, _, _) = Setup("first\n/novo\nsecond\n/sair\n");

        await runner.RunAsync(["chat"], CancellationToken.None);

        var posts = JobPosts(server);
        Assert.Equal(2, posts.Count);
        Assert.False(posts[1].RootElement.TryGetProperty("continuesFrom", out _));
        Assert.True(posts[1].RootElement.TryGetProperty("repoPath", out _));
    }

    [Fact]
    public async Task A_job_that_did_not_deliver_is_not_continued()
    {
        var (runner, server, stdout, _) = Setup("first\nsecond\n/sair\n", JobStatus.Failed);

        await runner.RunAsync(["chat"], CancellationToken.None);

        var posts = JobPosts(server);
        Assert.Equal(2, posts.Count);
        Assert.False(posts[1].RootElement.TryGetProperty("continuesFrom", out _));
        Assert.Contains("Job job-1: failed", stdout.ToString());
    }

    [Fact]
    public async Task Planejar_forces_a_plan_for_the_next_request_only()
    {
        var (runner, server, _, _) = Setup("/planejar\nfirst\nsecond\n/sair\n");

        await runner.RunAsync(["chat"], CancellationToken.None);

        var posts = JobPosts(server);
        Assert.False(posts[0].RootElement.GetProperty("skipPlan").GetBoolean());
        Assert.False(posts[1].RootElement.TryGetProperty("skipPlan", out _));
    }

    [Fact]
    public async Task Merge_calls_the_route_of_the_last_job_and_reports_it()
    {
        var (runner, server, stdout, _) = Setup("first\n/merge\n/sair\n");
        server.Routes["POST jobs/job-1/merge"] = _ => FakeCapatazHandler.Json(
            new MergeResponse(MergeStatuses.Merged, "capataz/job-1", "0123456789abcdef", null));

        var code = await runner.RunAsync(["chat"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains(server.Requests, r => r.Method == HttpMethod.Post && r.Path == "jobs/job-1/merge");
        Assert.Contains("Merge feito: capataz/job-1", stdout.ToString());
    }

    [Fact]
    public async Task Merge_refused_with_409_shows_the_reason_and_keeps_the_session()
    {
        var (runner, server, _, stderr) = Setup("/merge job-9\n/sair\n");
        server.Routes["POST jobs/job-9/merge"] = _ => FakeCapatazHandler.Json(
            new MergeResponse(MergeStatuses.Dirty, null, null, "uncommitted changes"), HttpStatusCode.Conflict);

        var code = await runner.RunAsync(["chat"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("Merge nao feito (dirty)", stderr.ToString());
        Assert.Contains("uncommitted changes", stderr.ToString());
    }

    [Fact]
    public async Task Descartar_calls_discard_and_stops_continuing_that_job()
    {
        var (runner, server, stdout, _) = Setup("first\n/descartar\nsecond\n/sair\n");
        server.Routes["POST jobs/job-1/discard"] = _ => FakeCapatazHandler.Json(new { deleted = new[] { "capataz/job-1" } });

        await runner.RunAsync(["chat"], CancellationToken.None);

        Assert.Contains(server.Requests, r => r.Method == HttpMethod.Post && r.Path == "jobs/job-1/discard");
        Assert.Contains("branches apagadas: capataz/job-1", stdout.ToString());
        var posts = JobPosts(server);
        Assert.False(posts[1].RootElement.TryGetProperty("continuesFrom", out _));
    }

    [Fact]
    public async Task Unknown_command_shows_the_help_and_creates_no_job()
    {
        var (runner, server, stdout, _) = Setup("/frobnicar\n/sair\n");

        var code = await runner.RunAsync(["chat"], CancellationToken.None);

        Assert.Equal(0, code);
        var text = stdout.ToString();
        Assert.Contains("Comando desconhecido: /frobnicar", text);
        Assert.Contains("/merge", text);
        Assert.Empty(JobPosts(server));
    }

    [Fact]
    public async Task Server_errors_do_not_end_the_session()
    {
        var (runner, server, stdout, stderr) = Setup("first\nsecond\n/sair\n");
        var calls = 0;
        server.Routes["POST jobs"] = _ => ++calls == 1
            ? FakeCapatazHandler.Json(new { title = "One or more validation errors occurred.", errors = new Dictionary<string, string[]> { ["prompt"] = ["is required"] } }, HttpStatusCode.BadRequest)
            : FakeCapatazHandler.Json(FakeCapatazHandler.Job("job-1", JobStatus.Planning, terminal: false), HttpStatusCode.Accepted);

        var code = await runner.RunAsync(["chat"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("prompt: is required", stderr.ToString());
        Assert.Contains("Job job-1: completed", stdout.ToString());
    }

    [Fact]
    public async Task End_of_input_leaves_the_session()
    {
        var (runner, server, _, _) = Setup("");

        Assert.Equal(0, await runner.RunAsync(["chat"], CancellationToken.None));
        Assert.Empty(JobPosts(server));
    }

    [Fact]
    public async Task No_arguments_with_an_input_opens_the_session()
    {
        var (runner, _, stdout, _) = Setup("/sair\n");

        Assert.Equal(0, await runner.RunAsync([], CancellationToken.None));
        Assert.Contains("Capataz - sessao interativa", stdout.ToString());
    }

    [Fact]
    public async Task Help_lists_the_interactive_mode()
    {
        var (runner, _, stdout, _) = Setup("");

        Assert.Equal(0, await runner.RunAsync(["help"], CancellationToken.None));
        Assert.Contains("chat", stdout.ToString());
        Assert.Contains("Interactive session", stdout.ToString());
    }

    [Fact]
    public void Chat_accepts_run_settings_but_not_plan_only()
    {
        Assert.Null(CliArgs.Parse(["chat", "--test", "t", "--build", "b", "--workers", "codex", "--force-claude"]).Error);
        Assert.NotNull(CliArgs.Parse(["chat", "--plan-only"]).Error);
    }
}
