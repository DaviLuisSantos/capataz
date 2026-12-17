using Capataz.Tests.Support;
using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class AdvisorReportTests
{
    private static readonly DateTimeOffset At = UsageEnv.Utc(2026, 11, 10);

    private static async Task JobAsync(UsageEnv env, string jobId, string suggested, string chosen,
        bool autoWorkers = true, bool completed = true, string? escalatedFrom = null, DateTimeOffset? at = null)
    {
        env.Time.Now = at ?? At;
        var decision = new RouteDecision(false, chosen, null, null, false, "r", "haiku", AutoWorkers: autoWorkers);
        var job = new JobCreated("repo", "prompt", null, null, [chosen], "main", "abc", false, SkipPlan: true,
            EscalatedFrom: escalatedFrom, Decision: decision,
            Advice: new AdvisorSuggestion("direct", suggested, null, "direct.default"));
        await env.Store.AppendAsync(jobId, JobEventTypes.JobCreated, job, new EventScope(jobId, null));
        if (completed)
            await env.JobCompletedAsync(jobId, false, env.Time.Now);
    }

    private static Task<AdvisorReport> ReportAsync(UsageEnv env) =>
        Build.AdvisorReportService(env.Store, Options.Create(new CapatazOptions()))
            .GetAsync(UsageEnv.Utc(2026, 11, 1, 0), UsageEnv.Utc(2026, 12, 1, 0), CancellationToken.None);

    private static async Task TrialJobAsync(UsageEnv env, string jobId, string? arm, bool? completed, int seconds = 10,
        string? escalatedFrom = null, decimal leadCost = 0)
    {
        env.Time.Now = At;
        var decision = new RouteDecision(false, "dsh", null, null, arm == PlanTrial.Lead, "r", "haiku",
            PlanTrial: arm is null ? null : new PlanTrial(arm, 0.5));
        await env.Store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated("repo", "prompt", null, null, ["dsh"], "main", "abc", false, SkipPlan: arm != PlanTrial.Lead,
                EscalatedFrom: escalatedFrom, Decision: decision),
            new EventScope(jobId, null));
        if (leadCost > 0)
            await env.Store.AppendAsync(jobId, JobEventTypes.PlanRejected,
                new PlanRejected("r", [new LeadUsage(null, leadCost, 1000, "sonnet", false)]), new EventScope(jobId, null));
        env.Time.Now = At.AddSeconds(seconds);
        if (completed == true)
            await env.JobCompletedAsync(jobId, false, env.Time.Now);
        else if (completed == false)
            await env.Store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed("x", []), new EventScope(jobId, null));
    }

    [Fact]
    public async Task The_lead_trial_is_summarized_per_arm_and_follows_the_planned_retry()
    {
        using var env = await UsageEnv.CreateAsync(At);
        await TrialJobAsync(env, "lead-ok", PlanTrial.Lead, true, seconds: 30, leadCost: 0.2m);
        await TrialJobAsync(env, "lead-bad", PlanTrial.Lead, false, seconds: 50);
        await TrialJobAsync(env, "direct-ok", PlanTrial.Direct, true, seconds: 10);
        // Failed directly, then its planned retry (not a draw of its own) completed 40 s after the request.
        await TrialJobAsync(env, "direct-retried", PlanTrial.Direct, false, seconds: 20);
        await env.Store.AppendAsync("direct-retried", JobEventTypes.JobEscalated, new JobEscalated("retry", "failed"),
            new EventScope("direct-retried", null));
        await TrialJobAsync(env, "retry", null, true, seconds: 40, escalatedFrom: "direct-retried", leadCost: 0.3m);
        await TrialJobAsync(env, "direct-running", PlanTrial.Direct, null);
        await TrialJobAsync(env, "no-draw", null, true);

        var trial = (await ReportAsync(env)).PlanTrial!;

        Assert.Equal(2, trial.Count);
        var direct = trial[0];
        Assert.Equal((PlanTrial.Direct, 2, 1.0, 1), (direct.Arm, direct.N, direct.Rate, direct.Escalated));
        Assert.Equal(0.15, direct.MeanCostUsd, 6);
        Assert.Equal(25, direct.MedianSeconds, 3);
        var lead = trial[1];
        Assert.Equal((PlanTrial.Lead, 2, 0.5, 0), (lead.Arm, lead.N, lead.Rate, lead.Escalated));
        Assert.Equal(0.1, lead.MeanCostUsd, 6);
        Assert.Equal(40, lead.MedianSeconds, 3);
    }

    [Fact]
    public async Task Without_a_draw_there_is_no_lead_trial()
    {
        using var env = await UsageEnv.CreateAsync(At);
        await JobAsync(env, "job", "dsh", "dsh");

        Assert.Null((await ReportAsync(env)).PlanTrial);
    }

    [Fact]
    public async Task Seventeen_of_twenty_is_ready()
    {
        using var env = await UsageEnv.CreateAsync(At);
        for (var i = 0; i < 20; i++)
            await JobAsync(env, $"job{i}", "dsh", i < 17 ? "dsh" : "codex");

        var report = await ReportAsync(env);

        Assert.Equal(20, report.Decisions);
        Assert.Equal(17, report.Agreed);
        Assert.Equal(0.85, report.Rate, 3);
        Assert.Equal(0, report.ClaudeOverCheap);
        Assert.True(report.ReadyToEnable);
        Assert.Equal(new RuleAgreement("direct.default", 20, 17), Assert.Single(report.ByRule));
        Assert.Equal(3, report.Divergences.Count);
        Assert.Equal("direct/dsh", report.Divergences[0].Suggested);
        Assert.Equal("direct/codex", report.Divergences[0].Chosen);
    }

    [Fact]
    public async Task One_claude_over_a_cheaper_worker_is_not_ready()
    {
        using var env = await UsageEnv.CreateAsync(At);
        for (var i = 0; i < 19; i++)
            await JobAsync(env, $"job{i}", "dsh", "dsh");
        await JobAsync(env, "job19", "claude", "dsh");

        var report = await ReportAsync(env);

        Assert.Equal(20, report.Decisions);
        Assert.Equal(1, report.ClaudeOverCheap);
        Assert.False(report.ReadyToEnable);
    }

    [Fact]
    public async Task Counts_fixed_choices_and_completed_routed_ones_only()
    {
        using var env = await UsageEnv.CreateAsync(At);
        await JobAsync(env, "routed-done", "dsh", "dsh");
        await JobAsync(env, "routed-unfinished", "dsh", "dsh", completed: false);
        await JobAsync(env, "fixed-unfinished", "dsh", "codex", autoWorkers: false, completed: false);
        await JobAsync(env, "escalation", "dsh", "dsh", escalatedFrom: "routed-done");
        await JobAsync(env, "outside", "dsh", "dsh", at: UsageEnv.Utc(2026, 10, 20));
        await env.JobCreatedAsync("no-advice", At, null);

        var report = await ReportAsync(env);

        Assert.Equal(2, report.Decisions);
        Assert.Equal(1, report.Agreed);
        Assert.Equal("fixed-unfinished", Assert.Single(report.Divergences).JobId);
        Assert.False(report.ReadyToEnable);
    }

    private static async Task BanditJobAsync(UsageEnv env, string jobId, string arm, bool applied = true,
        bool skipPlan = true)
    {
        env.Time.Now = At;
        var trace = new BanditTrace("bandit-v1", ["dsh", "codex"],
            new Dictionary<string, double> { ["dsh"] = 0.5, ["codex"] = 0.5 }, arm, 0.5, applied, "change", "repo", 6);
        var decision = new RouteDecision(false, arm, null, null, false, "r", "rules", Bandit: trace);
        await env.Store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated("repo", "prompt", null, null, [arm], "main", "abc", false, SkipPlan: skipPlan, Decision: decision),
            new EventScope(jobId, null));
    }

    [Fact]
    public async Task Off_policy_uses_applied_decisions_and_keeps_failed_and_cancelled_jobs()
    {
        using var env = await UsageEnv.CreateAsync(At);
        await BanditJobAsync(env, "done", "dsh");
        await env.WorkerAsync("done", "s1", "dsh", 1, 1, 0.5m, 10, At);
        await env.JobCompletedAsync("done", false, At);
        await BanditJobAsync(env, "failed", "dsh");
        await env.JobFailedAsync("failed", At);
        await BanditJobAsync(env, "cancelled", "codex");
        await env.Store.AppendAsync("cancelled", JobEventTypes.JobCancelled, new JobCancelled("x", []),
            new EventScope("cancelled", null));
        await BanditJobAsync(env, "running", "codex");
        await BanditJobAsync(env, "shadow", "codex", applied: false);
        await env.JobCompletedAsync("shadow", false, At);
        await BanditJobAsync(env, "planned", "codex", skipPlan: false);
        await env.JobCompletedAsync("planned", false, At);

        var offPolicy = (await ReportAsync(env)).OffPolicy;

        Assert.NotNull(offPolicy);
        Assert.Equal(3, offPolicy.Logged);
        Assert.Equal(new[] { "codex", "dsh" }, offPolicy.Arms.Select(a => a.Arm));
        var dsh = offPolicy.Arms[1];
        Assert.Equal(2, dsh.N);
        Assert.Equal(0.5, dsh.Rate, 6);
        Assert.Equal(0.5, dsh.MeanCostUsd, 6);
        Assert.True(dsh.WilsonLow < 0.5 && dsh.WilsonHigh > 0.5);
        Assert.Equal(new[] { "sempre codex", "sempre dsh", "greedy-média" }, offPolicy.Estimates.Select(e => e.Policy));
        Assert.Equal(0.5, offPolicy.Estimates[1].Snips, 6);
        Assert.Equal(2, offPolicy.Estimates[1].Ess, 6);
        Assert.Equal(0, offPolicy.Estimates[0].Snips, 6);
    }

    [Fact]
    public async Task Off_policy_is_absent_without_applied_decisions()
    {
        using var env = await UsageEnv.CreateAsync(At);
        await JobAsync(env, "job", "dsh", "dsh");

        Assert.Null((await ReportAsync(env)).OffPolicy);
    }

    [Fact]
    public void The_parser_accepts_advisor_only_for_stats()
    {
        var parsed = CliArgs.Parse(["stats", "--advisor", "--from", "2026-11-01"]);

        Assert.Null(parsed.Error);
        Assert.True(parsed.Has("advisor"));
        Assert.NotNull(CliArgs.Parse(["list", "--advisor"]).Error);
    }
}
