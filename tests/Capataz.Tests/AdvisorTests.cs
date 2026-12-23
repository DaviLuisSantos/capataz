using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class AdvisorTests
{
    private const string Job = "job-1";

    private static string Envelope(string result) =>
        "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"duration_ms\":2000,\"total_cost_usd\":0.31," +
        "\"usage\":{\"input_tokens\":10,\"cache_creation_input_tokens\":100,\"cache_read_input_tokens\":1000,\"output_tokens\":50}," +
        "\"modelUsage\":{\"claude-opus-test\":{}},\"result\":" + JsonSerializer.Serialize(result) + "}";

    private static async Task<string> WriteFake(TempDir dir, string output)
    {
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "out.json"), output);
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-claude.cmd");
            await File.WriteAllTextAsync(exe,
                "@echo off\r\necho %*> \"%~dp0args.txt\"\r\ncd > \"%~dp0cwd.txt\"\r\nmore > \"%~dp0stdin.txt\"\r\nset > \"%~dp0env.txt\"\r\ntype \"%~dp0out.json\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-claude.sh");
            await File.WriteAllTextAsync(exe,
                "#!/bin/sh\nd=$(dirname \"$0\")\necho \"$@\" > \"$d/args.txt\"\npwd > \"$d/cwd.txt\"\ncat > \"$d/stdin.txt\"\nenv > \"$d/env.txt\"\ncat \"$d/out.json\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return exe;
    }

    private static async Task SeedJobAsync(UsageEnv env, string repo, bool finished = false)
    {
        var scope = new EventScope(Job, null);
        await env.Store.AppendAsync(Job, JobEventTypes.JobCreated,
            new JobCreated(repo, "Add a Slug.Truncate method", null, null, ["dsh"], "main", "abc", false), scope);
        var subtask = new Subtask("T1", "Truncate", "d", ["a.cs"], [], "ok", "dsh");
        await env.Store.AppendAsync(Job, JobEventTypes.PlanCreated, new PlanCreated(1, new Plan([subtask]), [], []), scope);
        if (finished)
            await env.Store.AppendAsync(Job, JobEventTypes.JobFailed, new JobFailed("boom", []), scope);
    }

    private static AdvisorService Service(
        UsageEnv env, string exe, IBudgetGuard? budget = null, decimal? cap = 0.5m, IWorkerHealth? health = null)
    {
        var options = new CapatazOptions();
        options.Advisor.Executable = exe;
        options.Advisor.TimeoutSeconds = 30;
        options.Advisor.MaxBudgetUsd = cap;
        // The data folder sits next to the fake executable, inside the test's temporary directory.
        var paths = new DataPaths(Path.Combine(Path.GetDirectoryName(exe)!, "data"));
        return Build.AdvisorService(env.Store, Options.Create(options), budget, health: health, paths: paths);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Asks_opus_read_only_with_the_cap_and_records_the_answer_on_the_subtask()
    {
        using var env = await UsageEnv.CreateAsync(UsageEnv.Utc(2026, 3, 10));
        using var dir = new TempDir("capataz-advisor");
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        var exe = await WriteFake(dir, Envelope("Use Math.Min on the length."));
        await SeedJobAsync(env, repo);

        string? leaked = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", "should-not-leak");
        AdvisorResult result;
        try
        {
            result = await Service(env, exe).AskAsync(Job, "T1", "How do I truncate safely?", CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", leaked);
        }

        Assert.Equal(AdvisorStatus.Ok, result.Status);
        Assert.Equal("Use Math.Min on the length.", result.Answer);
        Assert.Equal("claude-opus-test", result.Model);
        Assert.Equal(0.31m, result.CostUsd);
        Assert.Equal(1110, result.Tokens!.InputTokens);

        var args = File.ReadAllText(Path.Combine(dir.Path, "args.txt"));
        Assert.Contains("--max-budget-usd 0.5", args);
        Assert.Contains("--model opus", args);
        Assert.Contains("--permission-mode plan", args);
        Assert.Contains("--disallowedTools Edit,Write,NotebookEdit,Bash", args);
        Assert.Contains("--no-session-persistence", args);
        var stdin = File.ReadAllText(Path.Combine(dir.Path, "stdin.txt"));
        Assert.Contains("How do I truncate safely?", stdin);
        Assert.Contains("Subtask T1: Truncate", stdin);
        Assert.DoesNotContain("ANTHROPIC_API_KEY", File.ReadAllText(Path.Combine(dir.Path, "env.txt")));

        var recorded = (await env.Store.ReadJobAsync(Job)).Single(e => e.Type == JobEventTypes.AdvisorAnswered);
        Assert.Equal(Job, recorded.JobId);
        Assert.Equal("T1", recorded.SubtaskId);
        var payload = recorded.GetPayload<AdvisorAnswered>();
        Assert.Equal("T1", payload.SubtaskId);
        Assert.Equal("How do I truncate safely?", payload.Question);
        Assert.Equal("Use Math.Min on the length.", payload.Answer);
        Assert.Null(payload.Error);
        Assert.Equal("claude-opus-test", payload.Model);
        Assert.Equal(0.31m, payload.CostUsd);
        Assert.Equal(2000, payload.DurationMs);
        Assert.Equal(50, payload.Tokens!.OutputTokens);
    }

    [Fact]
    public async Task The_cap_is_configurable()
    {
        using var env = await UsageEnv.CreateAsync(UsageEnv.Utc(2026, 3, 10));
        using var dir = new TempDir("capataz-advisor");
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        var exe = await WriteFake(dir, Envelope("ok"));
        await SeedJobAsync(env, repo);

        await Service(env, exe, cap: 1.25m).AskAsync(Job, "T1", "q", CancellationToken.None);

        Assert.Contains("--max-budget-usd 1.25", File.ReadAllText(Path.Combine(dir.Path, "args.txt")));
    }

    [Fact]
    public async Task A_refusal_of_the_claude_budget_runs_nothing_and_records_nothing()
    {
        using var env = await UsageEnv.CreateAsync(UsageEnv.Utc(2026, 3, 10));
        using var dir = new TempDir("capataz-advisor");
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        var exe = await WriteFake(dir, Envelope("never"));
        await SeedJobAsync(env, repo);

        var result = await Service(env, exe, new RefusingBudget()).AskAsync(Job, "T1", "q", CancellationToken.None);

        Assert.Equal(AdvisorStatus.Refused, result.Status);
        Assert.Contains("budget_exceeded", result.Detail);
        Assert.False(File.Exists(Path.Combine(dir.Path, "args.txt")));
        Assert.DoesNotContain(await env.Store.ReadJobAsync(Job), e => e.Type == JobEventTypes.AdvisorAnswered);
    }

    [Fact]
    public async Task Each_call_counts_as_a_claude_call_and_shows_in_the_stats()
    {
        using var env = await UsageEnv.CreateAsync(UsageEnv.Utc(2026, 3, 10));
        using var dir = new TempDir("capataz-advisor");
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        var exe = await WriteFake(dir, Envelope("ok"));
        await SeedJobAsync(env, repo);
        var options = new CapatazOptions();
        options.Budget.ClaudeCallsPerDay = 1;
        var guard = Build.BudgetGuard(env.Store, Options.Create(options), env.Time);

        var first = await Service(env, exe, guard).AskAsync(Job, "T1", "one", CancellationToken.None);
        var second = await Service(env, exe, guard).AskAsync(Job, "T1", "two", CancellationToken.None);

        Assert.Equal(AdvisorStatus.Ok, first.Status);
        Assert.Equal(AdvisorStatus.Refused, second.Status);
        Assert.Equal(1, (await guard.GetStatusAsync(null, CancellationToken.None)).ClaudeCallsToday);

        var stats = await new StatsService(env.Store, Options.Create(new CapatazOptions()))
            .GetAsync(UsageEnv.Utc(2026, 3, 1), UsageEnv.Utc(2026, 4, 1), CancellationToken.None);
        var advisor = Assert.Single(stats.ByWorker, w => w.Worker == "advisor");
        Assert.False(advisor.Paid);
        Assert.Equal(1, advisor.Totals.Calls);
        Assert.Equal(1110, advisor.Totals.InputTokens);
        Assert.Equal(0.31m, advisor.Totals.Cost.SubscriptionEquivalentUsd);
        Assert.Equal(1, stats.ByRole.Advisor!.Calls);
    }

    [Fact]
    public async Task A_call_that_gives_no_answer_is_still_recorded()
    {
        using var env = await UsageEnv.CreateAsync(UsageEnv.Utc(2026, 3, 10));
        using var dir = new TempDir("capataz-advisor");
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        var exe = await WriteFake(dir,
            "{\"type\":\"result\",\"subtype\":\"error_max_budget_usd\",\"is_error\":true,\"duration_ms\":900,\"total_cost_usd\":0.5}");
        await SeedJobAsync(env, repo);

        var result = await Service(env, exe).AskAsync(Job, "T1", "q", CancellationToken.None);

        Assert.Equal(AdvisorStatus.Failed, result.Status);
        Assert.Contains("budget cap", result.Detail);
        var payload = (await env.Store.ReadJobAsync(Job)).Single(e => e.Type == JobEventTypes.AdvisorAnswered).GetPayload<AdvisorAnswered>();
        Assert.Null(payload.Answer);
        Assert.Equal(0.5m, payload.CostUsd);
    }

    [Fact]
    public async Task An_expired_login_opens_the_claude_circuit_and_an_answer_that_quotes_it_does_not()
    {
        using var env = await UsageEnv.CreateAsync(UsageEnv.Utc(2026, 3, 10));
        using var dir = new TempDir("capataz-advisor");
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        var exe = await WriteFake(dir, Envelope("The CLI asks you to run /login."));
        await SeedJobAsync(env, repo);
        var health = Build.WorkerHealthTracker(Options.Create(new CapatazOptions()));
        var service = Service(env, exe, health: health);

        var good = await service.AskAsync(Job, "T1", "q", CancellationToken.None);

        Assert.Equal(AdvisorStatus.Ok, good.Status);
        Assert.True(health.IsAvailable("claude"));

        await File.WriteAllTextAsync(Path.Combine(dir.Path, "out.json"),
            """{"type":"result","subtype":"success","is_error":true,"result":"Login expired · Run /login to sign in again"}""");
        var refused = await service.AskAsync(Job, "T1", "q", CancellationToken.None);

        Assert.Equal(AdvisorStatus.Failed, refused.Status);
        Assert.Contains("Login expired", refused.Detail);
        Assert.False(health.IsAvailable("claude"));
    }

    [Fact]
    public async Task Reads_the_subtask_worktree_when_it_is_on_disk()
    {
        using var env = await UsageEnv.CreateAsync(UsageEnv.Utc(2026, 3, 10));
        using var dir = new TempDir("capataz-advisor");
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        var exe = await WriteFake(dir, Envelope("ok"));
        await SeedJobAsync(env, repo);
        await env.Store.AppendAsync(Job, JobEventTypes.SubtaskScheduled, new SubtaskScheduled("T1", "task-1", "dsh", "capataz/t1", []),
            new EventScope(Job, "T1"));
        var worktree = Directory.CreateDirectory(new DataPaths(Path.Combine(dir.Path, "data")).TaskWorktree("task-1")).FullName;

        await Service(env, exe).AskAsync(Job, "T1", "q", CancellationToken.None);

        Assert.EndsWith(Path.GetFileName(worktree), File.ReadAllText(Path.Combine(dir.Path, "cwd.txt")).Trim());
        Assert.Contains("subtask's worktree", File.ReadAllText(Path.Combine(dir.Path, "stdin.txt")));
    }

    [Fact]
    public async Task Unknown_job_unknown_subtask_finished_job_and_empty_question_are_refused_without_a_call()
    {
        using var env = await UsageEnv.CreateAsync(UsageEnv.Utc(2026, 3, 10));
        using var dir = new TempDir("capataz-advisor");
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        var exe = await WriteFake(dir, Envelope("never"));
        await SeedJobAsync(env, repo);
        var service = Service(env, exe);

        Assert.Equal(AdvisorStatus.JobNotFound, (await service.AskAsync("nope", "T1", "q", CancellationToken.None)).Status);
        Assert.Equal(AdvisorStatus.SubtaskNotFound, (await service.AskAsync(Job, "T9", "q", CancellationToken.None)).Status);
        Assert.Equal(AdvisorStatus.EmptyQuestion, (await service.AskAsync(Job, "T1", "  ", CancellationToken.None)).Status);
        Assert.False(File.Exists(Path.Combine(dir.Path, "args.txt")));

        await env.Store.AppendAsync(Job, JobEventTypes.JobFailed, new JobFailed("boom", []), new EventScope(Job, null));
        Assert.Equal(AdvisorStatus.JobFinished, (await service.AskAsync(Job, "T1", "q", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task The_mcp_tool_is_listed_and_calls_the_advice_endpoint()
    {
        string? body = null;
        var handler = new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/jobs/job-1/subtasks/T1/advice")
            {
                body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"answer":"Use Math.Min.","model":"claude-opus","costUsd":0.3,"durationMs":10}""", Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), handler);
        var server = new McpServer(client, new StringReader(""), new StringWriter());

        var list = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", CancellationToken.None);
        using var listDoc = JsonDocument.Parse(list!);
        var tool = listDoc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Single(t => t.GetProperty("name").GetString() == "capataz_ask_advisor");
        Assert.Equal(["jobId", "subtaskId", "question"],
            tool.GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(x => x.GetString()).ToArray());

        var call = await server.HandleLineAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"capataz_ask_advisor","arguments":{"jobId":"job-1","subtaskId":"T1","question":"How?"}}}""",
            CancellationToken.None);
        using var callDoc = JsonDocument.Parse(call!);
        var result = callDoc.RootElement.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean());
        Assert.Equal("Use Math.Min.", result.GetProperty("content")[0].GetProperty("text").GetString());
        using var sent = JsonDocument.Parse(body!);
        Assert.Equal("How?", sent.RootElement.GetProperty("question").GetString());
    }

    [Fact]
    public async Task The_mcp_tool_reports_a_budget_refusal_as_an_error()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("""{"title":"Claude budget refused the call.","detail":"budget_exceeded: claude_day"}""", Encoding.UTF8, "application/problem+json"),
        });
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), handler);
        var server = new McpServer(client, new StringReader(""), new StringWriter());

        var call = await server.HandleLineAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"capataz_ask_advisor","arguments":{"jobId":"job-1","subtaskId":"T1","question":"How?"}}}""",
            CancellationToken.None);

        using var doc = JsonDocument.Parse(call!);
        var result = doc.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("budget_exceeded", result.GetProperty("content")[0].GetProperty("text").GetString());
    }

    private sealed class RefusingBudget : IBudgetGuard
    {
        public Task<BudgetDecision> CheckWorkerAsync(string worker, IReadOnlyList<string> allowedWorkers, string? jobId, string? subtaskId, bool force, CancellationToken ct) =>
            Task.FromResult(new BudgetDecision(BudgetAction.Allow, worker, null));

        public Task<BudgetDecision> CheckClaudeCallAsync(string? jobId, bool force, CancellationToken ct) =>
            Task.FromResult(new BudgetDecision(BudgetAction.Refuse, "claude", "budget_exceeded: claude_day limit"));

        public Task<BudgetStatus> GetStatusAsync(DateTimeOffset? now, CancellationToken ct) =>
            Task.FromResult(new BudgetStatus("2026-03", 0, null, 0, 1, 1, 1, null, false, true));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fn(request));
    }
}
