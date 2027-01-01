using System.Net;
using System.Text.Json;
using Capataz.Cli;
using Capataz.Core.Jobs;
using Capataz.Core.Workspaces;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>
/// V2-T06: CLI <c>workspaces</c> commands and the MCP workspace tools.
/// </summary>
public class WorkspaceCliMcpTests
{
    private static Workspace Workspace(string id = "ws-1", string? pending = null, string? previous = null) => new(
        Id: id,
        Name: "Capataz",
        Description: "The Capataz repo",
        Icon: null,
        Color: null,
        RepoPath: "D:/repo",
        DefaultBaseRef: "main",
        Instructions: "current instructions",
        MemoryMode: "inherit",
        DefaultWorker: null,
        DefaultModel: null,
        TestCommand: null,
        BuildCommand: null,
        AutoMerge: null,
        ArchivedAt: null,
        CreatedAt: DateTimeOffset.UnixEpoch,
        UpdatedAt: DateTimeOffset.UnixEpoch,
        PendingInstructions: pending,
        PreviousInstructions: previous);

    private static WorkspaceDetail Detail(Workspace ws) => new(ws, []);

    private static (CliRunner Runner, FakeCapatazHandler Server, StringWriter Out, StringWriter Err) Setup()
    {
        var server = new FakeCapatazHandler();
        server.Routes["GET health"] = _ => FakeCapatazHandler.Json(
            new { status = "ok", version = "1", pid = 1, workingSetBytes = 1 });
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runner = new CliRunner(stdout, stderr, server)
        {
            ReconnectDelay = TimeSpan.FromMilliseconds(10),
        };
        return (runner, server, stdout, stderr);
    }

    [Fact]
    public async Task List_prints_one_row_per_workspace_and_forwards_include_archived()
    {
        var (runner, server, stdout, _) = Setup();
        server.Routes["GET workspaces"] = _ => FakeCapatazHandler.Json(new[]
        {
            new WorkspaceSummary(Workspace("ws-1"), ActiveThreads: 2, ContextItemCount: 3),
            new WorkspaceSummary(Workspace("ws-2"), ActiveThreads: 0, ContextItemCount: 0),
        });

        var code = await runner.RunAsync(["workspaces", "list"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("ws-1  Capataz", stdout.ToString());
        Assert.Contains("ws-2  Capataz", stdout.ToString());
        Assert.Contains("GET workspaces", server.Requests.Select(r => $"{r.Method} {r.Path}").ToArray());
    }

    [Fact]
    public async Task List_include_archived_flag_is_parsed_and_forwarded()
    {
        // Regression: --include-archived was documented and read by the runner but missing from
        // CliArgs.Flags, so args.Has("include-archived") was always false.
        var parsed = CliArgs.Parse(["workspaces", "list", "--include-archived"]);
        Assert.Null(parsed.Error);
        Assert.True(parsed.Has("include-archived"));

        var (runner, server, _, _) = Setup();
        server.Routes["GET workspaces"] = _ => FakeCapatazHandler.Json(Array.Empty<WorkspaceSummary>());

        var code = await runner.RunAsync(["workspaces", "list", "--include-archived"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("GET workspaces", server.Requests.Select(r => $"{r.Method} {r.Path}").ToArray());
    }

    [Fact]
    public async Task Create_posts_name_and_options()
    {
        var (runner, server, stdout, _) = Setup();
        server.Routes["POST workspaces"] = _ => FakeCapatazHandler.Json(Detail(Workspace()));

        var code = await runner.RunAsync(
            ["workspaces", "create", "Capataz", "--repo-path", "D:/repo", "--instructions-mode", "auto"],
            CancellationToken.None);

        Assert.Equal(0, code);
        var body = JsonDocument.Parse(server.BodyOf("POST", "workspaces")!).RootElement;
        Assert.Equal("Capataz", body.GetProperty("name").GetString());
        Assert.Equal("D:/repo", body.GetProperty("repoPath").GetString());
        Assert.Equal("auto", body.GetProperty("instructionsMode").GetString());
        Assert.Contains("created with id ws-1", stdout.ToString());
    }

    [Fact]
    public async Task Instructions_refresh_posts_force_apply_and_prints_outcome()
    {
        var (runner, server, stdout, _) = Setup();
        server.Routes["POST workspaces/ws-1/instructions/refresh"] = _ => FakeCapatazHandler.Json(
            new InstructionsRefreshResult(true, false, "new instructions", "jobs completed", "claude", Detail(Workspace())));

        var code = await runner.RunAsync(
            ["workspaces", "instructions", "ws-1", "refresh", "--force-apply"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("forceApply", server.BodyOf("POST", "workspaces/ws-1/instructions/refresh"));
        var text = stdout.ToString();
        Assert.Contains("Updated=True, Applied=False", text);
        Assert.Contains("Reason: jobs completed", text);
        Assert.Contains("Provider: claude", text);
    }

    [Theory]
    [InlineData("accept", "Pending instructions accepted and applied.")]
    [InlineData("discard", "Pending instructions discarded.")]
    [InlineData("revert", "Instructions reverted to previous version.")]
    public async Task Instructions_accept_discard_revert_hit_their_own_endpoints(string action, string expected)
    {
        var (runner, server, stdout, _) = Setup();
        server.Routes[$"POST workspaces/ws-1/instructions/{action}"] = _ => FakeCapatazHandler.Json(Detail(Workspace()));

        var code = await runner.RunAsync(["workspaces", "instructions", "ws-1", action], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains(expected, stdout.ToString());
        Assert.Contains(
            $"POST workspaces/ws-1/instructions/{action}",
            server.Requests.Select(r => $"{r.Method} {r.Path}").ToArray());
    }

    [Fact]
    public async Task Instructions_accept_reports_a_missing_workspace_as_an_error()
    {
        var (runner, _, _, stderr) = Setup();

        var code = await runner.RunAsync(["workspaces", "instructions", "ws-1", "accept"], CancellationToken.None);

        Assert.Equal(1, code);
        Assert.Contains("Error", stderr.ToString());
    }

    [Fact]
    public async Task Context_add_and_remove_hit_their_endpoints()
    {
        var (runner, server, stdout, _) = Setup();
        server.Routes["POST workspaces/ws-1/context"] = _ => FakeCapatazHandler.Json(
            new WorkspaceContextItem("ctx-1", "ws-1", "note", "Label", "Value", false, 0, DateTimeOffset.UnixEpoch));
        server.Routes["DELETE workspaces/ws-1/context/ctx-1"] = _ => FakeCapatazHandler.Json(new { deleted = true });

        var add = await runner.RunAsync(
            ["workspaces", "context", "ws-1", "add", "--kind", "note", "--label", "Label", "--value", "Value"],
            CancellationToken.None);
        var remove = await runner.RunAsync(
            ["workspaces", "context", "ws-1", "remove", "ctx-1"], CancellationToken.None);

        Assert.Equal(0, add);
        Assert.Equal(0, remove);
        Assert.Contains("Context item 'ctx-1' added", stdout.ToString());
        Assert.Contains("POST workspaces/ws-1/context", server.Requests.Select(r => $"{r.Method} {r.Path}").ToArray());
        Assert.Contains("DELETE workspaces/ws-1/context/ctx-1", server.Requests.Select(r => $"{r.Method} {r.Path}").ToArray());
    }

    [Fact]
    public void Workspaces_is_a_known_command_and_instructions_is_a_known_subcommand()
    {
        var parsed = CliArgs.Parse(["workspaces", "instructions", "ws-1", "refresh"]);
        Assert.Null(parsed.Error);
        Assert.Equal("workspaces", parsed.Command);
    }

    [Fact]
    public async Task Show_and_get_resolve_workspace_by_case_insensitive_name()
    {
        var (runner, server, stdout, _) = Setup();
        server.Routes["GET workspaces"] = _ => FakeCapatazHandler.Json(new[]
        {
            new WorkspaceSummary(Workspace("ws-1"), ActiveThreads: 1, ContextItemCount: 0),
        });
        server.Routes["GET workspaces/ws-1"] = _ => FakeCapatazHandler.Json(Detail(Workspace("ws-1")));

        var showCode = await runner.RunAsync(["workspaces", "show", "capataz"], CancellationToken.None);
        var getCode = await runner.RunAsync(["workspaces", "get", "CAPATAZ"], CancellationToken.None);

        Assert.Equal(0, showCode);
        Assert.Equal(0, getCode);
        Assert.Contains("Id:          ws-1", stdout.ToString());
        Assert.Contains("Name:        Capataz", stdout.ToString());
        Assert.Contains(
            server.RequestsWithQuery,
            r => r.Method == HttpMethod.Get && string.Equals(r.Path, "workspaces?includeArchived=True", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("GET workspaces/ws-1", server.Requests.Select(r => $"{r.Method} {r.Path}").ToArray());
    }

    [Fact]
    public async Task Refresh_alias_resolves_workspace_by_name_and_forwards_force_apply()
    {
        var (runner, server, stdout, stderr) = Setup();
        server.Routes["GET workspaces"] = _ => FakeCapatazHandler.Json(new[]
        {
            new WorkspaceSummary(Workspace("ws-1"), ActiveThreads: 0, ContextItemCount: 0),
        });
        server.Routes["GET workspaces/ws-1"] = _ => FakeCapatazHandler.Json(Detail(Workspace("ws-1")));
        server.Routes["POST workspaces/ws-1/instructions/refresh"] = _ => FakeCapatazHandler.Json(
            new InstructionsRefreshResult(true, true, "refreshed", "manual", "claude", Detail(Workspace("ws-1"))));

        var ok = await runner.RunAsync(["workspaces", "refresh", "capataz", "--force-apply"], CancellationToken.None);
        var missing = await runner.RunAsync(["workspaces", "refresh", "unknown-ws"], CancellationToken.None);

        Assert.Equal(0, ok);
        Assert.Contains("forceApply", server.BodyOf("POST", "workspaces/ws-1/instructions/refresh"));
        Assert.Contains("Updated=True, Applied=True", stdout.ToString());
        Assert.Equal(1, missing);
        Assert.Contains("unknown-ws", stderr.ToString());
    }

    [Fact]
    public async Task Run_with_workspace_resolves_case_insensitive_name_and_sends_resolved_id()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var (runner, server, stdout, _) = Setup();
        runner.WorkingDirectory = repo.Path;
        var ws = Workspace("ws-1") with { RepoPath = repo.Path, DefaultWorker = "codex" };
        server.Routes["GET workspaces"] = _ => FakeCapatazHandler.Json(new[]
        {
            new WorkspaceSummary(ws, ActiveThreads: 0, ContextItemCount: 0),
        });
        server.Routes["GET workspaces/ws-1"] = _ => FakeCapatazHandler.Json(Detail(ws));
        server.Routes["POST jobs"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job("job-1", JobStatus.Completed), HttpStatusCode.Accepted);
        server.Routes["GET jobs/job-1"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job("job-1", JobStatus.Completed));
        server.Routes["GET jobs/job-1/events"] = _ => FakeCapatazHandler.Sse(
            ("1", "job.completed", new { }));

        var code = await runner.RunAsync(
            ["run", "add feature", "--workspace", "cApAtAz", "--test", "true"],
            CancellationToken.None);

        Assert.Equal(0, code);
        var body = JsonDocument.Parse(server.BodyOf("POST", "jobs")!).RootElement;
        Assert.Equal("ws-1", body.GetProperty("workspaceId").GetString());
        Assert.Contains("Using workspace 'Capataz' (ws-1)", stdout.ToString());
    }

    [Fact]
    public async Task Pause_sends_the_reason_the_date_and_what_to_do_with_the_running_jobs()
    {
        var (runner, server, stdout, stderr) = Setup();
        var until = DateTimeOffset.UtcNow.AddDays(3);
        server.Routes["GET workspaces/ws-1"] = _ => FakeCapatazHandler.Json(Detail(Workspace("ws-1")));
        server.Routes["POST workspaces/ws-1/pause"] = _ => FakeCapatazHandler.Json(
            Detail(Workspace("ws-1") with { Pause = new WorkspacePause(DateTimeOffset.UtcNow, "on holiday", until) }));

        var code = await runner.RunAsync(["workspaces", "pause", "ws-1", "--reason", "on holiday", "--until", until.ToString("O"),
            "--running", "pause"], CancellationToken.None);

        Assert.Equal(0, code);
        var body = JsonDocument.Parse(server.BodyOf("POST", "workspaces/ws-1/pause")!).RootElement;
        Assert.Equal(until, body.GetProperty("until").GetDateTimeOffset());
        Assert.Equal(("on holiday", "pause"), (body.GetProperty("reason").GetString(), body.GetProperty("running").GetString()));
        Assert.Contains("(on holiday)", stdout.ToString());

        Assert.NotEqual(0, await runner.RunAsync(["workspaces", "pause", "ws-1", "--until", "2020-01-01"], CancellationToken.None));
        Assert.Contains("--until needs a future date", stderr.ToString());
    }

    [Fact]
    public void McpServer_exposes_workspace_tools()
    {
        // The MCP server advertises workspace tools alongside the job tools.
        var source = File.ReadAllText(FindRepoFile(Path.Combine("src", "Capataz.Cli", "McpServer.cs")));
        Assert.Contains("capataz_list_workspaces", source);
        Assert.Contains("capataz_get_workspace", source);
        Assert.Contains("capataz_create_workspace", source);
        Assert.Contains("capataz_refresh_instructions", source);
    }

    private static string FindRepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not find repository file '{relativePath}' starting from '{AppContext.BaseDirectory}'.");
    }
}
