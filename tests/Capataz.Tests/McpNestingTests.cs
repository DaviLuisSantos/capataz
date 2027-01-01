using System.Net;
using System.Text.Json;
using Capataz.Cli;

namespace Capataz.Tests;

/// <summary>A worker whose CLI has <c>capataz mcp</c> configured must not create or merge jobs through it.</summary>
public sealed class McpNestingTests
{
    private static McpServer Server(bool insideWorker, List<string> calls, string? subtask = null)
    {
        var client = new CapatazClient(new Uri("http://localhost:5317/"), new Handler(calls));
        return new McpServer(client, new StringReader(""), new StringWriter(), _ => Task.FromResult(insideWorker),
            environment: name => name == "CAPATAZ_SUBTASK_ID" ? subtask : null);
    }

    [Fact]
    public async Task A_worker_only_sees_the_read_only_tools_the_advisor_and_the_question_to_the_caller()
    {
        var response = await Server(true, []).HandleLineAsync(
            """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", CancellationToken.None);

        using var doc = JsonDocument.Parse(response!);
        var names = doc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()).Order().ToArray();
        Assert.Equal(
            new[]
            {
                "capataz_ask_advisor", "capataz_ask_caller", "capataz_check_compile", "capataz_diff_job", "capataz_get_job", "capataz_get_workspace",
                "capataz_list_jobs", "capataz_list_workspaces", "capataz_recall", "capataz_wait_all", "capataz_wait_job", "capataz_workers",
            },
            names);
    }

    [Fact]
    public async Task A_worker_that_got_the_server_from_capataz_is_only_told_how_to_ask()
    {
        var server = Server(true, [], subtask: "main");

        using var list = JsonDocument.Parse((await server.HandleLineAsync(
            """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", CancellationToken.None))!);
        using var start = JsonDocument.Parse((await server.HandleLineAsync(
            """{"jsonrpc":"2.0","id":2,"method":"initialize","params":{}}""", CancellationToken.None))!);

        Assert.Equal(["capataz_ask_advisor", "capataz_ask_caller", "capataz_check_compile"], list.RootElement.GetProperty("result").GetProperty("tools")
            .EnumerateArray().Select(t => t.GetProperty("name").GetString()!).Order());
        Assert.DoesNotContain("capataz_create_job", start.RootElement.GetProperty("result").GetProperty("instructions").GetString());
    }

    [Theory]
    [InlineData("capataz_create_job")]
    [InlineData("capataz_merge_job")]
    [InlineData("capataz_open_pr")]
    [InlineData("capataz_local_git")]
    [InlineData("capataz_pause_job")]
    [InlineData("capataz_release_job")]
    [InlineData("capataz_sync_base")]
    [InlineData("capataz_cancel_job")]
    [InlineData("capataz_steer_job")]
    [InlineData("capataz_retry_subtask")]
    [InlineData("capataz_resume_job")]
    [InlineData("capataz_discard_job")]
    [InlineData("capataz_execute_plan")]
    [InlineData("capataz_job_activity")]
    [InlineData("capataz_job_artifacts")]
    [InlineData("capataz_create_workspace")]
    [InlineData("capataz_pause_workspace")]
    [InlineData("capataz_resume_workspace")]
    [InlineData("capataz_refresh_instructions")]
    [InlineData("capataz_reply_question")]
    public async Task A_worker_cannot_call_a_tool_that_changes_anything(string tool)
    {
        var calls = new List<string>();
        var line = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call",
            @params = new { name = tool, arguments = new { jobId = "j", repoPath = "r", prompt = "p", text = "t", name = "n", workspaceId = "w" } },
        });

        var response = await Server(true, calls).HandleLineAsync(line, CancellationToken.None);

        using var doc = JsonDocument.Parse(response!);
        var result = doc.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("worker", result.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Outside_a_worker_every_tool_but_the_question_to_the_caller_is_listed()
    {
        var response = await Server(false, []).HandleLineAsync(
            """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", CancellationToken.None);

        using var doc = JsonDocument.Parse(response!);
        var tools = doc.RootElement.GetProperty("result").GetProperty("tools");
        Assert.Equal(McpTools.All.Count(tool => McpTools.NameOf(tool) is not ("capataz_ask_caller" or "capataz_check_compile")), tools.GetArrayLength());
        Assert.DoesNotContain("capataz_ask_caller", tools.EnumerateArray().Select(t => t.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Outside_a_worker_the_question_to_the_caller_is_refused()
    {
        var calls = new List<string>();

        var response = await Server(false, calls).HandleLineAsync(
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"capataz_ask_caller","arguments":{"question":"q","jobId":"j","subtaskId":"s"}}}""",
            CancellationToken.None);

        using var doc = JsonDocument.Parse(response!);
        Assert.True(doc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Empty(calls);
    }

    [Fact]
    public void Finds_an_ancestor_through_the_parent_chain()
    {
        var parents = new Dictionary<int, int> { [40] = 30, [30] = 20, [20] = 10 };
        int? ParentOf(int pid) => parents.TryGetValue(pid, out var p) ? p : null;

        Assert.True(ProcessAncestry.DescendsFrom(40, 10, ParentOf));
        Assert.False(ProcessAncestry.DescendsFrom(40, 99, ParentOf));
        Assert.False(ProcessAncestry.DescendsFrom(10, 40, ParentOf));
    }

    [Fact]
    public void A_cycle_of_reused_pids_ends()
    {
        var parents = new Dictionary<int, int> { [40] = 30, [30] = 40 };
        Assert.False(ProcessAncestry.DescendsFrom(40, 10, pid => parents[pid]));
    }

    [Fact]
    public void Reads_the_real_parent_of_a_child_process()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            return;
        var psi = OperatingSystem.IsWindows()
            ? new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1")
            : new System.Diagnostics.ProcessStartInfo("sleep", "30");
        psi.RedirectStandardOutput = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        using var child = System.Diagnostics.Process.Start(psi)!;
        try
        {
            Assert.Equal(Environment.ProcessId, ProcessAncestry.ParentOf(child.Id));
        }
        finally
        {
            child.Kill(entireProcessTree: true);
        }
    }

    private sealed class Handler(List<string> calls) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            calls.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
