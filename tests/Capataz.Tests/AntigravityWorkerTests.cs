using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class AntigravityWorkerTests
{
    private const string PlanJson =
        "{\"summary\":\"s\",\"subtasks\":[{\"id\":\"T1\",\"title\":\"t\",\"description\":\"d\",\"files\":[\"a.cs\"],\"dependsOn\":[],\"acceptance\":\"ok\",\"worker\":\"dsh\"}]}";

    private static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", name);

    private static string[] Fixture(string name) => File.ReadAllLines(FixturePath(name));

    private static ValueTask Ignore(OutputLine line) => ValueTask.CompletedTask;

    private static AntigravityProfileOptions Profile(string? model = "claude-sonnet-5-5-low", string? effort = null) =>
        new() { Model = model, Effort = effort };

    /// <summary>Fake agy: records args and stdin next to itself and prints the fixture as its stream.</summary>
    private static async Task<string> WriteFake(TempDir dir, string fixture)
    {
        File.Copy(FixturePath(fixture), Path.Combine(dir.Path, "events.ndjson"), overwrite: true);
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-agy.cmd");
            await File.WriteAllTextAsync(exe,
                "@echo off\r\nset \"D=%~dp0\"\r\necho %*> \"%D%args.txt\"\r\nmore > \"%D%stdin.txt\"\r\ntype \"%D%events.ndjson\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-agy.sh");
            await File.WriteAllTextAsync(exe,
                "#!/bin/sh\nd=$(dirname \"$0\")\necho \"$@\" > \"$d/args.txt\"\ncat > \"$d/stdin.txt\"\ncat \"$d/events.ndjson\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return exe;
    }

    [Fact]
    public void BuildArguments_Edit_UsesAcceptEdits()
    {
        var args = AntigravityWorker.BuildArguments(new AntigravityOptions(), Profile());

        Assert.Equal("--mode=accept-edits", args[0]);
        Assert.Contains("--model=claude-sonnet-5-5-low", args);
        Assert.Equal("stream-json", args[args.ToList().IndexOf("--output-format") + 1]);
        Assert.DoesNotContain(args, a => a.StartsWith("--effort", StringComparison.Ordinal));
        Assert.DoesNotContain("--settings", args);
    }

    [Fact]
    public void BuildArguments_ReadOnly_UsesPlanMode()
    {
        var args = AntigravityWorker.BuildArguments(new AntigravityOptions(), Profile(), readOnly: true);

        Assert.Equal("--mode=plan", args[0]);
        Assert.DoesNotContain("--mode=accept-edits", args);
    }

    [Fact]
    public void BuildArguments_SettingsWinOverTheProfile()
    {
        var args = AntigravityWorker.BuildArguments(
            new AntigravityOptions(), Profile("gemini-4-neon-low", "low"), new WorkerSettings("claude-opus-5", "high"));

        Assert.Contains("--model=claude-opus-5", args);
        Assert.Contains("--effort=high", args);
        Assert.DoesNotContain("--model=gemini-4-neon-low", args);
    }

    [Fact]
    public void BuildArguments_ProfileGivesModelAndEffort_WhenSettingsAreEmpty()
    {
        var args = AntigravityWorker.BuildArguments(
            new AntigravityOptions(), Profile("gemini-4-neon-low", "low"), new WorkerSettings(Model: " "));

        Assert.Contains("--model=gemini-4-neon-low", args);
        Assert.Contains("--effort=low", args);
    }

    [Fact]
    public void BuildArguments_PermissionsJson_GoesAfterSettingsFlag()
    {
        const string json = "{\"permissions\":{\"allow\":[]}}";
        var args = AntigravityWorker.BuildArguments(new AntigravityOptions { PermissionsJson = json }, Profile());

        Assert.Equal(json, args[args.ToList().IndexOf("--settings") + 1]);
    }

    [Fact]
    public void BuildArguments_NoModel_OmitsTheFlag()
    {
        var args = AntigravityWorker.BuildArguments(new AntigravityOptions(), Profile(model: null));

        Assert.DoesNotContain(args, a => a.StartsWith("--model", StringComparison.Ordinal));
    }

    [Fact]
    public void Worker_ExposesNameAndExecutable()
    {
        var worker = new AntigravityWorker("agy-sonnet", new AntigravityOptions { Executable = "agy-x" }, Profile());

        Assert.Equal("agy-sonnet", worker.Name);
        Assert.Equal("agy-x", ((IExecutableWorker)worker).Executable);
    }

    [Fact]
    public async Task RunAsync_Edit_GivesFinalMessageTokensAndPromptOnStdin()
    {
        using var dir = new TempDir();
        var exe = await WriteFake(dir, "agy-sonnet-edit.ndjson");
        var worker = new AntigravityWorker("agy-sonnet",
            new AntigravityOptions { Executable = exe, Instructions = "Shell rules here." }, Profile());

        var result = await worker.RunAsync(dir.Path, "fix it", TimeSpan.FromSeconds(30), Ignore,
            CancellationToken.None, new WorkerSettings(Effort: "low"));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("b.txt", result.FinalMessage);
        Assert.StartsWith("I created b.txt", result.FinalMessage);
        Assert.NotNull(result.Tokens);
        Assert.Equal(29636, result.Tokens!.CachedInputTokens);
        Assert.Equal(15736 + 29636, result.Tokens.InputTokens);
        Assert.Equal(377, result.Tokens.OutputTokens);
        Assert.Null(result.FailureReason);

        var args = File.ReadAllText(Path.Combine(dir.Path, "args.txt"));
        Assert.Contains("--mode=accept-edits", args);
        Assert.Contains("--model=claude-sonnet-5-5-low", args);
        Assert.Contains("--effort=low", args);
        Assert.Contains("stream-json", args);
        Assert.DoesNotContain("fix it", args);

        var stdin = File.ReadAllText(Path.Combine(dir.Path, "stdin.txt"));
        Assert.StartsWith("Shell rules here.", stdin.TrimStart());
        Assert.Contains("fix it", stdin);
        Assert.Contains(WorkerPrompts.EditOnly, stdin);
    }

    [Fact]
    public async Task RunAsync_ReadOnly_UsesPlanModeAndSkipsTheEditOnlyInstruction()
    {
        using var dir = new TempDir();
        var exe = await WriteFake(dir, "agy-plan-question.ndjson");
        var worker = new AntigravityWorker("agy-gemini", new AntigravityOptions { Executable = exe }, Profile("gemini-4-neon-low"));

        var result = await worker.RunAsync(dir.Path, "what is in a.txt?\n" + WorkerPrompts.ReadOnly, TimeSpan.FromSeconds(30),
            Ignore, CancellationToken.None);

        Assert.Equal("alpha", result.FinalMessage);
        Assert.Equal(12844 + 8526, result.Tokens!.InputTokens);
        Assert.Contains("--mode=plan", File.ReadAllText(Path.Combine(dir.Path, "args.txt")));
        var stdin = File.ReadAllText(Path.Combine(dir.Path, "stdin.txt"));
        Assert.DoesNotContain(WorkerPrompts.EditOnly, stdin);
        Assert.Contains(WorkerPrompts.ReadOnly, stdin);
    }

    [Fact]
    public async Task RunAsync_FailOnOutput_SetsTheFailureReason()
    {
        using var dir = new TempDir();
        var exe = await WriteFake(dir, "agy-sonnet-edit.ndjson");
        var worker = new AntigravityWorker("agy-sonnet",
            new AntigravityOptions { Executable = exe, FailOnOutput = "\"step_type\":\"(?<reason>tool)\"" }, Profile());

        var result = await worker.RunAsync(dir.Path, "fix it", TimeSpan.FromSeconds(30), Ignore, CancellationToken.None);

        Assert.Equal("tool", result.FailureReason);
    }

    [Fact]
    public async Task RunAsync_InvalidFailOnOutput_Throws()
    {
        using var dir = new TempDir();
        var exe = await WriteFake(dir, "agy-sonnet-edit.ndjson");
        var worker = new AntigravityWorker("agy-sonnet",
            new AntigravityOptions { Executable = exe, FailOnOutput = "(" }, Profile());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            worker.RunAsync(dir.Path, "p", TimeSpan.FromSeconds(30), Ignore, CancellationToken.None));
    }

    [Fact]
    public async Task RunAsync_MissingExecutable_Throws()
    {
        using var dir = new TempDir();
        var worker = new AntigravityWorker("ghost", new AntigravityOptions { Executable = "capataz-no-such-agy" }, Profile());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            worker.RunAsync(dir.Path, "p", TimeSpan.FromSeconds(5), Ignore, CancellationToken.None));
    }

    [Fact]
    public void Lead_BuildArguments_UsesPlanModeAndTheSchema()
    {
        var request = new LeadRequest("/repo", "do it", ["dsh", "codex"], null, null);
        var args = AntigravityLead.BuildArguments(request, "claude-sonnet-5-5-low");

        Assert.Equal("--mode=plan", args[0]);
        Assert.Contains("--model=claude-sonnet-5-5-low", args);
        Assert.Equal("stream-json", args[args.ToList().IndexOf("--output-format") + 1]);
        var schema = args[args.ToList().IndexOf("--json-schema") + 1];
        Assert.Contains("subtasks", schema);
        Assert.Contains("\"dsh\"", schema);
    }

    [Fact]
    public void Lead_Parse_ReadsThePlanFromTheResultResponse()
    {
        var lines = new[]
        {
            "{\"event\":\"init\",\"conversation_id\":\"c1\",\"init\":{}}",
            "{\"event\":\"result\",\"result\":{\"conversation_id\":\"c1\",\"status\":\"SUCCESS\",\"response\":" +
            System.Text.Json.JsonSerializer.Serialize("```json\n" + PlanJson + "\n```") +
            ",\"num_turns\":2,\"usage\":{\"input_tokens\":100,\"output_tokens\":20,\"thinking_tokens\":5,\"cache_read_tokens\":40}}}",
        };

        var result = AntigravityLead.Parse(lines, 0, "", 1234, "claude-sonnet-5-5-low");

        Assert.Null(result.Error);
        Assert.Single(result.Plan!.Subtasks);
        Assert.Equal("T1", result.Plan.Subtasks[0].Id);
        Assert.Equal("antigravity", result.Usage.Provider);
        Assert.Equal(1234, result.Usage.DurationMs);
        Assert.Equal(2, result.Usage.Turns);
        Assert.Equal(140, result.Usage.Tokens!.InputTokens);
        Assert.Equal(40, result.Usage.Tokens.CachedInputTokens);
    }

    [Fact]
    public void Lead_Parse_FindsTheJsonAfterProse()
    {
        var response = System.Text.Json.JsonSerializer.Serialize("Here is the plan:\n" + PlanJson + "\nDone.");
        var lines = new[]
        {
            "{\"event\":\"result\",\"result\":{\"status\":\"SUCCESS\",\"response\":" + response + "}}",
        };

        var result = AntigravityLead.Parse(lines, 0, "", 10, null);

        Assert.Null(result.Error);
        Assert.NotNull(result.Plan);
    }

    [Fact]
    public void Lead_Parse_PlainQuestionFixture_IsNotAPlan()
    {
        var result = AntigravityLead.Parse(Fixture("agy-plan-question.ndjson"), 0, "", 10, "gemini-4-neon-low");

        Assert.Null(result.Plan);
        Assert.Contains("could not be parsed", result.Error);
        Assert.NotNull(result.Usage.Tokens);
    }

    [Fact]
    public void Lead_Parse_WithoutResult_Fails()
    {
        var lines = Fixture("agy-sonnet-edit.ndjson").Where(l => !l.Contains("\"event\":\"result\"")).ToArray();

        var result = AntigravityLead.Parse(lines, 1, "boom", 10, null);

        Assert.Null(result.Plan);
        Assert.Contains("without a result", result.Error);
        Assert.Contains("boom", result.Error);
    }

    [Fact]
    public void Lead_Parse_NonZeroExit_Fails()
    {
        var lines = new[]
        {
            "{\"event\":\"result\",\"result\":{\"status\":\"ERROR\",\"response\":\"quota exhausted\"}}",
        };

        var result = AntigravityLead.Parse(lines, 1, "", 10, null);

        Assert.Null(result.Plan);
        Assert.Contains("quota exhausted", result.Error);
    }

    [Fact]
    public void Lead_BuildArguments_AddsSharedSettings()
    {
        var request = new LeadRequest("/repo", "do it", ["dsh"], null, null);
        var args = AntigravityLead.BuildArguments(request, null, new AntigravityOptions { PermissionsJson = "{\"p\":1}" });
        Assert.Equal("{\"p\":1}", args[args.ToList().IndexOf("--settings") + 1]);
        Assert.DoesNotContain("--settings", AntigravityLead.BuildArguments(request, null, new AntigravityOptions()));
    }

    [Fact]
    public async Task Lead_SharedInstructionsGoFirstOnStdin_AndOnLineGetsEveryLine()
    {
        using var dir = new TempDir();
        var exe = await WriteFake(dir, "agy-plan-question.ndjson");
        var lead = new AntigravityLead(new AntigravityLeadOptions { Executable = exe },
            new AntigravityOptions { Instructions = "Shell rules here." });
        var lines = new List<string>();

        await lead.PlanAsync(new LeadRequest(dir.Path, "do it", ["dsh"], null, null)
        {
            OnLine = l => { lines.Add(l); return ValueTask.CompletedTask; },
        }, CancellationToken.None);

        Assert.StartsWith("Shell rules here.", File.ReadAllText(Path.Combine(dir.Path, "stdin.txt")).TrimStart());
        Assert.NotEmpty(lines);
    }

    [Fact]
    public async Task Lead_FailOnOutput_Fails()
    {
        using var dir = new TempDir();
        var exe = await WriteFake(dir, "agy-sonnet-edit.ndjson");
        var lead = new AntigravityLead(new AntigravityLeadOptions { Executable = exe },
            new AntigravityOptions { FailOnOutput = "\"step_type\":\"(?<reason>tool)\"" });

        var result = await lead.PlanAsync(new LeadRequest(dir.Path, "do it", ["dsh"], null, null), CancellationToken.None);

        Assert.Null(result.Plan);
        Assert.Contains("tool", result.Error);
    }

    [Fact]
    public async Task Lead_MissingExecutable_FailsWithoutThrowing()
    {
        using var dir = new TempDir();
        var lead = new AntigravityLead(new AntigravityLeadOptions { Executable = "capataz-no-such-agy" });

        var result = await lead.PlanAsync(new LeadRequest(dir.Path, "do it", ["dsh"], null, null), CancellationToken.None);

        Assert.Equal("antigravity", lead.Name);
        Assert.Null(result.Plan);
        Assert.Contains("was not found", result.Error);
        Assert.Equal("antigravity", result.Usage.Provider);
    }
}
