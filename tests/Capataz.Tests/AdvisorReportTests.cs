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
        new AdvisorReportService(env.Store, Options.Create(new CapatazOptions()))
            .GetAsync(UsageEnv.Utc(2026, 11, 1, 0), UsageEnv.Utc(2026, 12, 1, 0), CancellationToken.None);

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

    [Fact]
    public void The_parser_accepts_advisor_only_for_stats()
    {
        var parsed = CliArgs.Parse(["stats", "--advisor", "--from", "2026-11-01"]);

        Assert.Null(parsed.Error);
        Assert.True(parsed.Has("advisor"));
        Assert.NotNull(CliArgs.Parse(["list", "--advisor"]).Error);
    }
}
