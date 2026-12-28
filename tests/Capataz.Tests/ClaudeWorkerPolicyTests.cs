using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class ClaudeWorkerPolicyTests
{
    [Fact]
    public void BuildArguments_with_command_policy_allows_only_prefixed_bash_tools()
    {
        var policy = new CommandPolicy(["ffprobe", "npx hyperframes lint", "  dotnet test  ", "", "bad;rm -rf /", "bad,WebFetch"]);

        var args = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w", new WorkerSettings(Commands: policy));

        Assert.Equal("Read,Edit,Write,Glob,Grep,Bash", ValueAfter(args, "--tools"));
        Assert.Equal("PowerShell,WebFetch,WebSearch", ValueAfter(args, "--disallowedTools"));
        Assert.Single(args, a => a == "--allowedTools");
        Assert.Equal("Bash(ffprobe:*),Bash(npx hyperframes lint:*),Bash(dotnet test:*)", ValueAfter(args, "--allowedTools"));

        // Combines with pre-approved MCP tools in a single --allowedTools flag.
        var mcp = new[] { new ResolvedMcpServer("figma", "http", Url: "https://mcp.figma.com/mcp", Trusted: true) };
        var withMcp = ClaudeWorker.BuildArguments(
            new ClaudeWorkerOptions(), "/w",
            new WorkerSettings(McpServers: mcp, Commands: new CommandPolicy(["ffprobe"])),
            mcpConfigPath: "/tmp/mcp.json");
        Assert.Single(withMcp, a => a == "--allowedTools");
        Assert.Equal("mcp__figma__*,Bash(ffprobe:*)", ValueAfter(withMcp, "--allowedTools"));

        // Empty or null policy keeps Bash denied as before.
        var plain = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w", new WorkerSettings());
        var empty = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w", new WorkerSettings(Commands: CommandPolicy.None));
        Assert.Equal(plain, empty);
        Assert.Equal("Read,Edit,Write,Glob,Grep", ValueAfter(empty, "--tools"));
        Assert.Equal("Bash,PowerShell,WebFetch,WebSearch", ValueAfter(empty, "--disallowedTools"));
        Assert.DoesNotContain("--allowedTools", empty);

        // Read-only runs never enable Bash even if a command policy is present.
        var readOnly = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w", new WorkerSettings(Commands: policy), readOnly: true);
        Assert.Equal("Read,Glob,Grep", ValueAfter(readOnly, "--tools"));
        Assert.Equal("Bash,PowerShell,WebFetch,WebSearch", ValueAfter(readOnly, "--disallowedTools"));
        Assert.DoesNotContain("--allowedTools", readOnly);
    }

    [Fact]
    public void BuildArguments_websearch_enabled_only_for_readonly_when_both_option_and_setting_true()
    {
        Assert.False(new ClaudeWorkerOptions().AllowWebSearch);
        var layers = new LayerSnapshot(new(), new(), new(), new(null, null, "embedded", null));
        var fields = ConfigSchema.Describe(layers, new ConfigurationBuilder().Build()).ToDictionary(f => f.Path);
        Assert.Equal("bool", fields["ClaudeWorker.AllowWebSearch"].Type);
        Assert.False(fields["ClaudeWorker.AllowWebSearch"].Default!.GetValue<bool>());

        var bothOff = ClaudeWorker.BuildArguments(
            new ClaudeWorkerOptions { AllowWebSearch = false }, "/w", new WorkerSettings(AllowWebSearch: false), readOnly: true);
        var optionOff = ClaudeWorker.BuildArguments(
            new ClaudeWorkerOptions { AllowWebSearch = false }, "/w", new WorkerSettings(AllowWebSearch: true), readOnly: true);
        var settingOff = ClaudeWorker.BuildArguments(
            new ClaudeWorkerOptions { AllowWebSearch = true }, "/w", new WorkerSettings(AllowWebSearch: false), readOnly: true);
        var settingNull = ClaudeWorker.BuildArguments(
            new ClaudeWorkerOptions { AllowWebSearch = true }, "/w", settings: null, readOnly: true);

        foreach (var denied in new[] { bothOff, optionOff, settingOff, settingNull })
        {
            Assert.Equal("Read,Glob,Grep", ValueAfter(denied, "--tools"));
            Assert.Equal("Bash,PowerShell,WebFetch,WebSearch", ValueAfter(denied, "--disallowedTools"));
        }

        var enabledReadOnly = ClaudeWorker.BuildArguments(
            new ClaudeWorkerOptions { AllowWebSearch = true }, "/w", new WorkerSettings(AllowWebSearch: true), readOnly: true);
        Assert.Equal("Read,Glob,Grep,WebSearch", ValueAfter(enabledReadOnly, "--tools"));
        Assert.Equal("Bash,PowerShell,WebFetch", ValueAfter(enabledReadOnly, "--disallowedTools"));

        var enabledChat = ClaudeWorker.BuildArguments(
            new ClaudeWorkerOptions { AllowWebSearch = true }, "/w", new WorkerSettings(ChatMode: true, AllowWebSearch: true));
        Assert.Equal("Read,Glob,Grep,WebSearch", ValueAfter(enabledChat, "--tools"));
        Assert.Equal("Bash,PowerShell,WebFetch", ValueAfter(enabledChat, "--disallowedTools"));
    }

    [Fact]
    public void BuildArguments_websearch_never_enables_webfetch_or_edit_runs()
    {
        var editArgs = ClaudeWorker.BuildArguments(
            new ClaudeWorkerOptions { AllowWebSearch = true }, "/w",
            new WorkerSettings(AllowWebSearch: true), readOnly: false);
        var editTools = ValueAfter(editArgs, "--tools").Split(',');
        var editDenied = ValueAfter(editArgs, "--disallowedTools").Split(',');
        Assert.DoesNotContain("WebSearch", editTools);
        Assert.DoesNotContain("WebFetch", editTools);
        Assert.Contains("WebSearch", editDenied);
        Assert.Contains("WebFetch", editDenied);

        var roArgs = ClaudeWorker.BuildArguments(
            new ClaudeWorkerOptions { AllowWebSearch = true }, "/w",
            new WorkerSettings(AllowWebSearch: true), readOnly: true);
        var roTools = ValueAfter(roArgs, "--tools").Split(',');
        var roDenied = ValueAfter(roArgs, "--disallowedTools").Split(',');
        Assert.DoesNotContain("WebFetch", roTools);
        Assert.DoesNotContain("Bash", roTools);
        Assert.DoesNotContain("PowerShell", roTools);
        Assert.Contains("WebFetch", roDenied);
        Assert.Contains("Bash", roDenied);
        Assert.Contains("PowerShell", roDenied);
    }

    [Fact]
    public async Task Validator_rejects_websearch_on_code_change_job()
    {
        var service = new JobService(
            store: null!,
            worktrees: new WorktreeManager(new GitClient(), Build.Reaper()),
            workers: new WorkerRegistry([]),
            catalog: null!,
            host: null!,
            options: Options.Create(new CapatazOptions
            {
                ClaudeWorker = new ClaudeWorkerOptions { AllowWebSearch = true },
            }),
            router: null!,
            issueReader: null!,
            signals: null!,
            projects: null!,
            bandit: null!,
            time: TimeProvider.System,
            admission: null!,
            approvedJobs: null!,
            workspaces: null!,
            threads: null!,
            folders: null!,
            kinds: new KindRegistry());

        var implicitChange = new CreateJobRequest(
            null, "Refactor the parser", null, null, null, null, null, WebSearch: true);
        var ex1 = await Assert.ThrowsAsync<JobValidationException>(() => service.CreateAsync(implicitChange));
        Assert.True(ex1.Errors.ContainsKey("webSearch"));

        var explicitChange = new CreateJobRequest(
            null, "Refactor the parser", null, null, null, null, null, Question: false, Chat: false, WebSearch: true);
        var ex2 = await Assert.ThrowsAsync<JobValidationException>(() => service.CreateAsync(explicitChange));
        Assert.True(ex2.Errors.ContainsKey("webSearch"));

        // A question request is not rejected for webSearch (only fails here because repoPath is null).
        var question = new CreateJobRequest(
            null, "How does routing work?", null, null, null, null, null, Question: true, WebSearch: true);
        var ex3 = await Assert.ThrowsAsync<JobValidationException>(() => service.CreateAsync(question));
        Assert.False(ex3.Errors.ContainsKey("webSearch"));
    }

    private static string ValueAfter(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count - 1; i++)
            if (args[i] == flag) return args[i + 1];
        throw new Xunit.Sdk.XunitException($"{flag} not found");
    }
}
