using System.Diagnostics;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Server;
using Capataz.Tests.Support;
using Xunit.Abstractions;

namespace Capataz.Tests;

public class CopilotWorkerTests
{
    /// <summary>
    /// Fake <c>copilot --acp</c>: records its arguments in the answer, asks permission to edit calc.py, writes it on
    /// approval and reports usage in its prompt answer. With FAKE_COPILOT_SIGNED_OUT=1 it refuses the session like a
    /// signed-out Copilot.
    /// </summary>
    private const string Script = """
        import readline from 'node:readline';
        import fs from 'node:fs';
        import path from 'node:path';
        const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
        const out = (o) => console.log(JSON.stringify(o));
        const args = process.argv.slice(2);
        let cwd = null, promptId = null, answer = null;
        rl.on('close', () => process.exit(0));
        rl.on('line', (line) => {
          if (!line.trim()) return;
          const msg = JSON.parse(line);
          if (msg.method === 'initialize') {
            out({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1 } });
          } else if (msg.method === 'session/new') {
            cwd = msg.params.cwd;
            if (process.env.FAKE_COPILOT_SIGNED_OUT === '1')
              out({ jsonrpc: '2.0', id: msg.id, error: { code: -32000, message: 'Not authenticated. Run `copilot login` first.' } });
            else
              out({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 's1', models: { availableModels: [{ modelId: 'auto' }], currentModelId: 'auto' } } });
          } else if (msg.method === 'session/set_model') {
            out({ jsonrpc: '2.0', id: msg.id, error: { code: -32602, message: 'set_model must not be used' } });
          } else if (msg.method === 'session/prompt') {
            promptId = msg.id;
            out({ jsonrpc: '2.0', id: 'perm-1', method: 'session/request_permission', params: {
              sessionId: 's1',
              options: [{ optionId: 'allow_once', kind: 'allow_once' }, { optionId: 'reject_once', kind: 'reject_once' }],
              toolCall: { toolCallId: 't1', kind: 'edit', title: 'Edit calc.py', locations: [{ path: path.join(cwd, 'calc.py') }] } } });
          } else if (msg.id === 'perm-1') {
            const allowed = msg.result?.outcome?.optionId === 'allow_once';
            if (allowed) fs.writeFileSync(path.join(cwd, 'calc.py'), 'def soma(a, b):\n    return a + b\n');
            answer = JSON.stringify({ args, allowed });
            out({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 's1', update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: answer } } } });
            out({ jsonrpc: '2.0', id: promptId, result: { stopReason: 'end_turn', usage: { inputTokens: 1000, outputTokens: 200, cachedReadTokens: 600, thoughtTokens: 50 } } });
          }
        });
        """;

    private static async Task<string> CreateFakeCopilotAsync(string dir)
    {
        await File.WriteAllTextAsync(Path.Combine(dir, "copilot.mjs"), Script);
        if (OperatingSystem.IsWindows())
        {
            var cmd = Path.Combine(dir, "fake-copilot.cmd");
            await File.WriteAllTextAsync(cmd, "@echo off\r\nnode \"%~dp0copilot.mjs\" %*\r\n");
            return cmd;
        }

        var sh = Path.Combine(dir, "fake-copilot.sh");
        await File.WriteAllTextAsync(sh, "#!/bin/sh\nexec node \"$(dirname \"$0\")/copilot.mjs\" \"$@\"\n");
        File.SetUnixFileMode(sh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return sh;
    }

    private static Task<WorkerResult> RunAsync(CopilotWorker worker, string dir, string prompt, WorkerSettings? settings = null) =>
        worker.RunAsync(dir, prompt, TimeSpan.FromSeconds(30), _ => ValueTask.CompletedTask, CancellationToken.None, settings);

    [Fact]
    public void Arguments_carry_acp_model_effort_cap_and_the_read_only_denial()
    {
        var worker = new CopilotWorker(new CopilotOptions { Model = "gpt-5.4", MaxAiCredits = 40, Arguments = ["--disable-builtin-mcps"] });

        var change = worker.AcpOptions("Fix it", new WorkerSettings(Model: "claude-sonnet-5-5", Effort: "low"));
        Assert.Equal(
            ["--acp", "--model", "claude-sonnet-5-5", "--reasoning-effort", "low", "--max-ai-credits", "40", "--disable-builtin-mcps"],
            change.Arguments);
        Assert.False(change.Pooled);
        Assert.Null(change.Model);

        var question = worker.AcpOptions("Where is X?\n\n" + WorkerPrompts.ReadOnly, null);
        Assert.Equal(["--acp", "--model", "gpt-5.4", "--max-ai-credits", "40", "--deny-tool", "write", "--disable-builtin-mcps"],
            question.Arguments);

        var plain = new CopilotWorker(new CopilotOptions()).AcpOptions("Fix it", null);
        Assert.Equal(["--acp"], plain.Arguments);
    }

    [Fact]
    public async Task Edits_the_file_with_the_model_on_the_command_line_and_reports_usage()
    {
        using var dir = new TempDir("capataz-copilot");
        var exe = await CreateFakeCopilotAsync(dir.Path);
        var work = Path.Combine(dir.Path, "work");
        Directory.CreateDirectory(work);
        await File.WriteAllTextAsync(Path.Combine(work, "calc.py"), "def soma(a, b):\n    return a - b\n");

        var worker = new CopilotWorker(new CopilotOptions { Executable = exe });
        var result = await RunAsync(worker, work, "Fix soma", new WorkerSettings(Model: "gpt-5.4"));

        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.FailureReason);
        Assert.Contains("a + b", await File.ReadAllTextAsync(Path.Combine(work, "calc.py")));
        var answer = JsonDocument.Parse(result.FinalMessage!).RootElement;
        Assert.True(answer.GetProperty("allowed").GetBoolean());
        var args = answer.GetProperty("args").EnumerateArray().Select(a => a.GetString()).ToList();
        Assert.Equal(new string?[] { "--acp", "--model", "gpt-5.4" }, args.Take(3).ToArray());
        Assert.Equal(new TokenUsage(1000, 600, 0, 200, 50), result.Tokens);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Read_only_task_rejects_the_edit_and_passes_deny_tool_write()
    {
        using var dir = new TempDir("capataz-copilot-ro");
        var exe = await CreateFakeCopilotAsync(dir.Path);
        var work = Path.Combine(dir.Path, "work");
        Directory.CreateDirectory(work);
        await File.WriteAllTextAsync(Path.Combine(work, "calc.py"), "def soma(a, b):\n    return a - b\n");

        var worker = new CopilotWorker(new CopilotOptions { Executable = exe });
        var result = await RunAsync(worker, work, "What does soma do?\n\n" + WorkerPrompts.ReadOnly);

        Assert.Contains("a - b", await File.ReadAllTextAsync(Path.Combine(work, "calc.py")));
        var answer = JsonDocument.Parse(result.FinalMessage!).RootElement;
        Assert.False(answer.GetProperty("allowed").GetBoolean());
        Assert.Contains("write", answer.GetProperty("args").EnumerateArray().Select(a => a.GetString()));
        Assert.Contains("read-only", result.FailureReason);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Signed_out_copilot_fails_as_an_auth_problem()
    {
        using var dir = new TempDir("capataz-copilot-auth");
        var exe = await CreateFakeCopilotAsync(dir.Path);
        var options = new CopilotOptions { Executable = exe };
        var worker = new CopilotWorker(options);

        Environment.SetEnvironmentVariable("FAKE_COPILOT_SIGNED_OUT", "1");
        InvalidOperationException error;
        try
        {
            error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(worker, dir.Path, "Fix soma"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("FAKE_COPILOT_SIGNED_OUT", null);
        }

        Assert.Contains("copilot login", error.Message);
        Assert.Equal(FailureClass.ProviderAuthOrBilling, FailureClassifier.Classify($"worker error: {error.Message}").Class);
    }

    [Theory]
    [InlineData("ACP prompt error: You've reached your weekly rate limit. Your limit resets Monday.", FailureClass.QuotaExhausted)]
    [InlineData("ACP prompt error: Plan: 100% used, resets 2027-01-01", FailureClass.QuotaExhausted)]
    [InlineData("ACP prompt error: You've hit the rate limit for this model.", FailureClass.RateLimited)]
    [InlineData("worker error: ACP session/new failed: {\"message\":\"Not authenticated\"}", FailureClass.ProviderAuthOrBilling)]
    [InlineData("copilot Error: Execution failed: Model \"gpt-5.2-codex\" is not available.", FailureClass.ProviderAuthOrBilling)]
    public void Copilot_messages_are_classified(string reason, FailureClass expected) =>
        Assert.Equal(expected, FailureClassifier.Classify(reason).Class);

    [Fact]
    public void An_execution_failed_answer_fails_the_run_with_its_text()
    {
        var answered = new WorkerResult(0, null, "Looking.\nError: Execution failed: Model \"gpt-5.2-codex\" is not available.\nmore",
            false, false, TimeSpan.FromSeconds(1));
        var failed = CopilotWorker.WithFailure(answered);
        Assert.Equal(1, failed.ExitCode);
        Assert.Equal("copilot Error: Execution failed: Model \"gpt-5.2-codex\" is not available.", failed.FailureReason);

        var fine = answered with { FinalMessage = "Fixed soma." };
        Assert.Same(fine, CopilotWorker.WithFailure(fine));
    }

    [Fact]
    public void Catalog_entry_is_pay_per_use_and_takes_the_family_of_the_configured_model()
    {
        var auto = WorkerDefaults.Resolve("copilot", new CapatazOptions());
        Assert.Equal(WorkerBilling.Money, auto.Billing);
        Assert.Null(auto.ModelFamily);
        Assert.False(auto.CheapRepair);
        Assert.InRange(auto.CostRank, 21, 30);

        var sonnet = WorkerDefaults.Resolve("copilot", new CapatazOptions { Copilot = { Model = "claude-sonnet-5-5" } });
        Assert.Equal("anthropic", sonnet.ModelFamily);
        Assert.Contains("copilot", new CapatazOptions().Budget.MoneyWorkers);
    }

    [Fact]
    public async Task Registered_only_when_enabled_and_the_executable_resolves()
    {
        using var dir = new TempDir("capataz-copilot-reg");
        var exe = await CreateFakeCopilotAsync(dir.Path);

        Assert.Single(ServiceCollectionExtensions.CopilotWorkers(new CopilotOptions { Executable = exe, Enabled = true }, TimeProvider.System));
        Assert.Empty(ServiceCollectionExtensions.CopilotWorkers(
            new CopilotOptions { Executable = Path.Combine(dir.Path, "missing-copilot.exe"), Enabled = true }, TimeProvider.System));
        Assert.Empty(ServiceCollectionExtensions.CopilotWorkers(new CopilotOptions { Executable = exe, Enabled = false }, TimeProvider.System));
        Assert.Empty(ServiceCollectionExtensions.CopilotWorkers(new CopilotOptions { Executable = exe }, TimeProvider.System)); // off by default
    }

    [Fact]
    public void Read_only_permission_rejects_edits_but_not_reads()
    {
        using var dir = new TempDir("capataz-copilot-perm");
        var edit = JsonDocument.Parse("""
            { "options": [{ "optionId": "a", "kind": "allow_once" }, { "optionId": "r", "kind": "reject_once" }],
              "toolCall": { "kind": "edit", "locations": [{ "path": "calc.py" }] } }
            """).RootElement;
        var read = JsonDocument.Parse("""
            { "options": [{ "optionId": "a", "kind": "allow_once" }, { "optionId": "r", "kind": "reject_once" }],
              "toolCall": { "kind": "read", "locations": [{ "path": "calc.py" }] } }
            """).RootElement;

        Assert.Equal((false, "r"), AcpWorker.DecidePermission(edit, dir.Path, readOnly: true));
        Assert.Equal((true, "a"), AcpWorker.DecidePermission(edit, dir.Path));
        Assert.Equal((true, "a"), AcpWorker.DecidePermission(read, dir.Path, readOnly: true));
    }
}

/// <summary>One real job with the installed Copilot CLI; runs only with CAPATAZ_REAL=1 (spends AI credits).</summary>
public class CopilotRealTests(ITestOutputHelper output)
{
    [RealFact]
    public async Task Real_copilot_fixes_the_sum_bug()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "calc.py"), "def soma(a, b):\n    return a - b\n");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "test_calc.py"),
            "from calc import soma\nassert soma(2, 3) == 5, soma(2, 3)\nprint('ok')\n");

        var worker = new CopilotWorker(new CopilotOptions
        {
            Executable = Environment.GetEnvironmentVariable("CAPATAZ_COPILOT") ?? "copilot",
            Model = Environment.GetEnvironmentVariable("CAPATAZ_COPILOT_MODEL"),
        });
        var prompt = WorkerPrompts.EnsureEditOnly("Fix the function soma in calc.py so that test_calc.py passes.");
        var result = await worker.RunAsync(repo.Path, prompt, TimeSpan.FromMinutes(5), line =>
        {
            output.WriteLine($"[{line.Stream}] {line.Text}");
            return ValueTask.CompletedTask;
        }, CancellationToken.None);

        var calc = await File.ReadAllTextAsync(Path.Combine(repo.Path, "calc.py"));
        output.WriteLine($"exit={result.ExitCode} timedOut={result.TimedOut} duration={result.Duration}");
        output.WriteLine($"tokens={result.Tokens} cost={result.EstimatedCostUsd}");
        output.WriteLine($"failure={result.FailureReason}");
        output.WriteLine($"final={result.FinalMessage}");
        output.WriteLine($"stderr={result.ErrorTail}");
        output.WriteLine($"calc.py:\n{calc}");

        Assert.Contains("a + b", calc.Replace("b + a", "a + b"));
    }
}
