using System.Text;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class LeadOptimizationTests
{
    private sealed class ScriptedBudget : IBudgetGuard
    {
        public bool RefuseClaude { get; set; }
        public int ClaudeChecks { get; private set; }

        public Task<BudgetDecision> CheckWorkerAsync(string worker, IReadOnlyList<string> allowedWorkers, string? jobId,
            string? subtaskId, bool force, CancellationToken ct) =>
            Task.FromResult(new BudgetDecision(BudgetAction.Allow, worker, null));

        public Task<BudgetDecision> CheckClaudeCallAsync(string? jobId, bool force, CancellationToken ct)
        {
            ClaudeChecks++;
            return Task.FromResult(RefuseClaude
                ? new BudgetDecision(BudgetAction.Refuse, "claude", "no calls left")
                : new BudgetDecision(BudgetAction.Allow, "claude", null));
        }

        public Task<BudgetStatus> GetStatusAsync(DateTimeOffset? now, CancellationToken ct) =>
            Task.FromResult(new BudgetStatus("2026-12", 0, null, 0, 0, 40, 0, 150, false, false));
    }

    private sealed class RecordingLead(string name, Func<LeadRequest, LeadResult> handler) : ILead
    {
        public string Name => name;
        public List<LeadRequest> Requests { get; } = [];

        public Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(handler(request));
        }
    }

    private sealed class FixedExplorer(ExplorerHandoff? handoff) : ILeadExplorer
    {
        public Task<ExplorerHandoff?> ExploreAsync(
            string jobId, JobCreated job, string directory, string worker, string? repoMap, CancellationToken ct, ExplorerFocus? focus = null) =>
            Task.FromResult(handoff);
    }

    // ---- Provider cascade in ModelPolicy --------------------------------------------------------------------

    [Fact]
    public async Task ModelPolicy_escalates_cheap_lead_to_escalation_provider_on_second_attempt_or_prior_failure()
    {
        var opts = new CapatazOptions
        {
            Lead = new LeadOptions
            {
                Provider = "dsh",
                Model = "sonnet",
                EscalationProvider = "claude",
                EscalatePriorFailure = true,
            },
        };
        var budget = new ScriptedBudget();
        var policy = Build.ModelPolicy(options: Options.Create(opts), budget: budget);

        var attempt1 = await policy.ChooseAsync(
            new PolicyRequest(CallRole.Lead, "j1", null, 1, 0, "dsh", null, null, [], false, RouteReasons.Plan),
            CancellationToken.None);
        Assert.Equal(("dsh", null, RouteReasons.Plan), (attempt1.Route.Worker, attempt1.Route.Model, attempt1.Route.Reason));
        Assert.Equal(0, budget.ClaudeChecks);

        var attempt2 = await policy.ChooseAsync(
            new PolicyRequest(CallRole.Lead, "j1", null, 2, 0, "dsh", null, null, [], false, RouteReasons.Plan),
            CancellationToken.None);
        Assert.Equal(("claude", "sonnet", RouteReasons.EscalationProvider), (attempt2.Route.Worker, attempt2.Route.Model, attempt2.Route.Reason));
        Assert.Equal(1, budget.ClaudeChecks);

        var priorFailure = await policy.ChooseAsync(
            new PolicyRequest(CallRole.Lead, "j2", null, 1, 0, "dsh", null, null, [], false, RouteReasons.Plan, EscalatedFromDirect: true),
            CancellationToken.None);
        Assert.Equal(("claude", "sonnet", RouteReasons.EscalationProvider), (priorFailure.Route.Worker, priorFailure.Route.Model, priorFailure.Route.Reason));

        opts.Lead.EscalatePriorFailure = false;
        var priorNoEscalate = await policy.ChooseAsync(
            new PolicyRequest(CallRole.Lead, "j3", null, 1, 0, "dsh", null, null, [], false, RouteReasons.Plan, EscalatedFromDirect: true),
            CancellationToken.None);
        Assert.Equal("dsh", priorNoEscalate.Route.Worker);

        budget.RefuseClaude = true;
        var refusedEscalation = await policy.ChooseAsync(
            new PolicyRequest(CallRole.Lead, "j4", null, 2, 0, "dsh", null, null, [], false, RouteReasons.Plan),
            CancellationToken.None);
        Assert.True(refusedEscalation.Proceed);
        Assert.Equal(("dsh", RouteReasons.Plan), (refusedEscalation.Route.Worker, refusedEscalation.Route.Reason));
    }

    [Fact]
    public async Task JobRunner_escalates_failed_cheap_lead_attempt_to_escalation_provider()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Lead.ReusePlans = false;
        h.Options.Lead.Provider = "dsh";
        h.Options.Lead.EscalationProvider = "claude";
        h.Options.Lead.Model = "sonnet";

        var cheapLead = new RecordingLead("dsh", _ =>
            new LeadResult(null, "invalid plan", new LeadUsage(null, 0.01m, 50, "deepseek-v4-pro", false, null, "dsh")));
        var claudeLead = new RecordingLead("claude", _ =>
            new LeadResult(new Plan([new Subtask("main", "Edit a", "Do a", ["a.txt"], [], "ok", "fake")]),
                null, new LeadUsage(null, 0.10m, 100, "sonnet", true, 2, null)));

        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { PlanOnly = true });
        var options = Options.Create(h.Options);
        var runner = Build.JobRunner(
            cheapLead, h.Scheduler, h.Store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(h.Worktrees, h.Paths, h.Store),
            new JobVerifier(new Verifier(h.Worktrees), h.Worktrees, h.Store, options, h.Paths),
            h.Repair, h.Worktrees, h.Paths, h.Guard,
            resolveLead: name => name == "claude" ? claudeLead : null);

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var state = JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);
        Assert.Equal(JobStatus.Planned, state.Status);
        Assert.Single(cheapLead.Requests);
        Assert.Single(claudeLead.Requests);
        Assert.Equal("sonnet", claudeLead.Requests[0].Model);
    }

    // ---- ExplorerHandoffFormat.RenderWithContext -------------------------------------------------------------

    [Fact]
    public async Task RenderWithContext_reads_safe_text_files_and_blocks_traversal_and_binaries()
    {
        using var dir = new TempDir("capataz-handoff-ctx");
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        var src = Directory.CreateDirectory(Path.Combine(repo, "src")).FullName;
        await File.WriteAllTextAsync(Path.Combine(src, "App.cs"), "public class App { public int Run() => 42; }");
        await File.WriteAllBytesAsync(Path.Combine(src, "lib.bin"), [0x01, 0x00, 0x02, 0x03]);
        await File.WriteAllBytesAsync(Path.Combine(src, "app.dll"), Encoding.UTF8.GetBytes("not text"));
        var outside = Path.Combine(dir.Path, "secret.txt");
        await File.WriteAllTextAsync(outside, "TOP_SECRET");

        var handoff = new ExplorerHandoff(
            ["src/App.cs", "src/missing.cs", "src/lib.bin", "src/app.dll", "../secret.txt", outside],
            ["App.Run"], [], [], "notes");

        var rendered = ExplorerHandoffFormat.RenderWithContext(handoff, repo, 4000, 10000);

        Assert.Contains("## Relevant file excerpts", rendered);
        Assert.Contains("### src/App.cs", rendered);
        Assert.Contains("public class App", rendered);
        Assert.DoesNotContain("TOP_SECRET", rendered);
        Assert.DoesNotContain("not text", rendered);
        Assert.DoesNotContain("### src/lib.bin", rendered);
        Assert.DoesNotContain("### src/missing.cs", rendered);
    }

    // ---- ClaudeLead SingleShot + Primer fix -----------------------------------------------------------------

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ClaudeLead_SingleShot_uses_empty_tools_and_Primer_omits_exclude_dynamic_sections()
    {
        using var dir = new TempDir("capataz-lead-ss");
        const string planJson =
            "{\"summary\":\"s\",\"subtasks\":[{\"id\":\"T1\",\"title\":\"t\",\"description\":\"d\",\"files\":[\"a.cs\"],\"dependsOn\":[],\"acceptance\":\"ok\",\"worker\":\"dsh\"}]}";
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "out.json"),
            "{\"type\":\"result\",\"is_error\":false,\"session_id\":\"s1\",\"total_cost_usd\":0.05,\"structured_output\":" + planJson + "}");

        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-claude.cmd");
            await File.WriteAllTextAsync(exe,
                "@echo off\r\necho %*>> \"%~dp0args.txt\"\r\nmore > nul\r\ntype \"%~dp0out.json\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-claude.sh");
            await File.WriteAllTextAsync(exe,
                "#!/bin/sh\nd=$(dirname \"$0\")\necho \"$@\" >> \"$d/args.txt\"\ncat > /dev/null\ncat \"$d/out.json\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        var lead = Build.ClaudeLead(new LeadOptions
        {
            Executable = exe,
            Primer = true,
            ExcludeDynamicSections = true,
            MaxTurns = 15,
            TimeoutSeconds = 30,
        });

        // The first job warms the primer in the background; the second one forks it.
        await lead.PlanAsync(new LeadRequest(repo, "job 1", ["dsh"], null, null, RepoMap: "a.cs", SingleShot: true), CancellationToken.None);
        await lead.PrimersWarmed();
        await lead.PlanAsync(new LeadRequest(repo, "job 2", ["dsh"], null, null, RepoMap: "a.cs", SingleShot: true), CancellationToken.None);

        var lines = File.ReadAllLines(Path.Combine(dir.Path, "args.txt"));
        Assert.All(lines, args => Assert.DoesNotContain("--exclude-dynamic-system-prompt-sections", args));
        // The forked planning call (last line) runs single-shot without tools or max-turns cap.
        var planCall = lines[^1];
        Assert.Contains("--resume s1 --fork-session", planCall);
        Assert.Contains("--tools ", planCall);
        Assert.DoesNotContain("--disallowedTools", planCall);
        Assert.DoesNotContain("--max-turns", planCall);
    }

    // ---- JobRunner two-stage SingleShot + retry with tools --------------------------------------------------

    [Fact]
    [Trait("Category", "Slow")]
    public async Task JobRunner_runs_first_attempt_SingleShot_with_explorer_context_and_retries_with_tools_on_failure()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "Sample.cs"), "class Sample { int X => 1; }");
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "Sample.cs"]);
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "add sample"]);
        var head = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Lead.ReusePlans = false;
        h.Options.Lead.ExplorerSingleShot = true;

        var attempt = 0;
        var lead = new RecordingLead("recording", _ =>
        {
            attempt++;
            return attempt == 1
                ? new LeadResult(null, "need to inspect more files", new LeadUsage(null, 0.02m, 50, "sonnet", true))
                : new LeadResult(new Plan([new Subtask("main", "T", "D", ["Sample.cs"], [], "ok", "fake")]),
                    null, new LeadUsage(null, 0.15m, 100, "sonnet", true));
        });

        var explorer = new FixedExplorer(new ExplorerHandoff(["Sample.cs"], ["Sample.X"], [], [], "Found Sample."));
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with
        {
            BaseCommit = head,
            PlanOnly = true,
            ExplorerTrial = new ExplorerTrial(ExplorerTrial.Explorer, 1.0, "codex"),
        });

        var options = Options.Create(h.Options);
        var runner = Build.JobRunner(
            lead, h.Scheduler, h.Store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(h.Worktrees, h.Paths, h.Store),
            new JobVerifier(new Verifier(h.Worktrees), h.Worktrees, h.Store, options, h.Paths),
            h.Repair, h.Worktrees, h.Paths, explorer: explorer);

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        Assert.Equal(2, lead.Requests.Count);
        Assert.True(lead.Requests[0].SingleShot);
        Assert.Contains("## Relevant file excerpts", lead.Requests[0].Explorer);
        Assert.Contains("class Sample", lead.Requests[0].Explorer);
        Assert.False(lead.Requests[1].SingleShot);
    }
}
