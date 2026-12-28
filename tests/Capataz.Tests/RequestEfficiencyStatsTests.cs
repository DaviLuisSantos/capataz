using Capataz.Core;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class RequestEfficiencyStatsTests
{
    private static readonly DateTimeOffset Start = UsageEnv.Utc(2026, 4, 1, 0);
    private static readonly DateTimeOffset End = Start.AddDays(1);

    [Fact]
    public async Task Previous_period_uses_its_own_success_and_request_counts()
    {
        using var env = await UsageEnv.CreateAsync(Start.AddDays(-1));
        var service = new StatsService(env.Store, Options.Create(new CapatazOptions()));
        var before = Start.AddHours(-8);
        await env.PlanCreatedAsync("prior", before, UsageEnv.Lead(10, 2, null, 30));
        await env.JobCompletedAsync("prior", false, before);
        await env.JobFailedAsync("other", before);
        await env.JobCompletedAsync("now", false, Start.AddHours(1));
        var report = await service.GetEfficiencyAsync(Start, End, default);
        Assert.Equal(1d, report.SuccessRate);
        Assert.NotNull(report.PreviousPeriod);
        Assert.Equal(0.5d, report.PreviousPeriod.SuccessRate);
        Assert.Equal(1d, report.PreviousPeriod.RequestsPerApprovedJob);
    }

    [Fact]
    public async Task GroupsRequestsByRoleAndNormalizedProvider()
    {
        using var env = await UsageEnv.CreateAsync(Start);
        var stats = new StatsService(env.Store, Options.Create(new CapatazOptions()));
        var at = Start.AddHours(1);
        await env.PlanCreatedAsync("ok", at, UsageEnv.Lead(10, 2, null, 30));
        var scope = new EventScope("ok", "task");
        await env.Store.AppendAsync("task", EventTypes.WorkerStarted, new WorkerStarted("gemini"), scope);
        await env.Store.AppendAsync("task", EventTypes.WorkerFinished,
            new WorkerFinished(0, new TokenUsage(100, 20, 0, 12, 0), 500, false, false, null,
                ApiCalls: new ApiCallMetrics(4, 2, 1, 1)), scope);
        var review = new CriticReview(true, "ok", [], "openrouter", 40, new TokenUsage(5, 1, 0, 3, 0));
        var job = new EventScope("ok", null);
        await env.Store.AppendAsync("ok", JobEventTypes.VisualFinished, new VisualFinished(review), job);
        await env.Store.AppendAsync("ok", JobEventTypes.TextFinished,
            new TextFinished(review with { Provider = "opencode" }, null, false, "abc"), job);
        await env.JobCompletedAsync("ok", false, at);
        await env.JobFailedAsync("bad", at);
        await env.JobCompletedAsync("preview", true, at);

        var report = await stats.GetEfficiencyAsync(Start, End, default);
        Assert.Equal((2, 1, 1, 0.5), (report.Jobs, report.ApprovedJobs, report.FailedJobs, report.SuccessRate));
        Assert.Equal(7, report.TotalApiRequests);
        Assert.Equal(7d, report.RequestsPerApprovedJob);
        Assert.True(report.PartialCoverage);
        Assert.NotNull(report.PreviousPeriod);
        Assert.Equal(Start.AddDays(-1), report.PreviousPeriod.From);
        Assert.Null(report.PreviousPeriod.RequestsPerApprovedJob);
        var roles = report.ByRole.ToDictionary(bucket => bucket.Key);
        Assert.Equal(3, roles.Count);
        Assert.Equal(new RequestEfficiencyBucket("planner", 1, 1, 0, 0, 0, 10, 2, 0, 30), roles["planner"]);
        Assert.Equal(new RequestEfficiencyBucket("worker", 1, 4, 2, 1, 1, 100, 12, 20, 500), roles["worker"]);
        Assert.Equal(new RequestEfficiencyBucket("reviewer", 2, 2, 0, 0, 0, 10, 6, 2, 80), roles["reviewer"]);
        var providers = report.ByProvider.ToDictionary(bucket => bucket.Key);
        Assert.Equal(roles["planner"] with { Key = "claude" }, providers["claude"]);
        Assert.Equal(roles["worker"] with { Key = "gemini" }, providers["gemini"]);
        Assert.Equal(roles["reviewer"] with { Key = "openrouter" }, providers["openrouter"]);

        var totals = (await stats.GetAsync(Start, End, default)).ByRole;
        Assert.Equal(1, totals.Lead.Calls);
        Assert.Equal(1, totals.Workers.Calls);
        Assert.Equal(2, totals.Reviewer?.Calls);
    }

    [Fact]
    public async Task LegacyWorkerCountsOnceWithoutApprovedJobs()
    {
        using var env = await UsageEnv.CreateAsync(Start);
        var stats = new StatsService(env.Store, Options.Create(new CapatazOptions()));
        await env.WorkerAsync("bad", "task", "gemini", 8, 3, null, 70, Start.AddHours(1));
        await env.JobFailedAsync("bad", Start.AddHours(2));
        await env.JobCompletedAsync("later", false, End.AddHours(1));

        var report = await stats.GetEfficiencyAsync(Start, End, default);
        Assert.Equal(1, report.TotalApiRequests);
        Assert.Equal(0d, report.RequestsPerApprovedJob);
        Assert.Equal(new RequestEfficiencyBucket("worker", 1, 1, 0, 0, 0, 8, 3, 0, 70), Assert.Single(report.ByRole));
        Assert.Null((await stats.GetAsync(Start, End, default)).ByRole.Reviewer);
    }
}
