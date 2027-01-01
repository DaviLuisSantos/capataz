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
            chain: null!,
            gate: null!,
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
