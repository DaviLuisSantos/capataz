using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Streaming;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

internal sealed class MutableTime(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>A real SQLite event store whose clock the test controls, with helpers that seed usage events.</summary>
internal sealed class UsageEnv : IDisposable
{
    private readonly TempDir _dir;

    private UsageEnv(TempDir dir, MutableTime time, SqliteEventStore store, DataPaths paths)
    {
        _dir = dir;
        Time = time;
        Store = store;
        Paths = paths;
    }

    public MutableTime Time { get; }
    public SqliteEventStore Store { get; }
    public DataPaths Paths { get; }

    public static async Task<UsageEnv> CreateAsync(DateTimeOffset now)
    {
        var dir = new TempDir();
        var paths = new DataPaths(dir.Path);
        var factory = new PooledDbContextFactory<CapatazDbContext>(
            new DbContextOptionsBuilder<CapatazDbContext>().UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
        var time = new MutableTime(now);
        return new UsageEnv(dir, time, new SqliteEventStore(factory, new TaskEventHub(), time), paths);
    }

    public static DateTimeOffset Utc(int y, int mo, int d, int h = 12) => new(y, mo, d, h, 0, 0, TimeSpan.Zero);

    public static LeadUsage Lead(long input, long output, decimal? cost, long durationMs) =>
        new(new TokenUsage(input, 0, 0, output, 0), cost, durationMs, "m", true);

    public async Task WorkerAsync(string jobId, string taskId, string worker, long input, long output, decimal? cost, long durationMs, DateTimeOffset at)
    {
        Time.Now = at;
        var scope = new EventScope(jobId, taskId);
        await Store.AppendAsync(taskId, EventTypes.WorkerStarted, new WorkerStarted(worker), scope);
        await Store.AppendAsync(taskId, EventTypes.WorkerFinished,
            new WorkerFinished(0, new TokenUsage(input, 0, 0, output, 0), durationMs, false, false, null, cost), scope);
    }

    public async Task PlanCreatedAsync(string jobId, DateTimeOffset at, params LeadUsage[] attempts)
    {
        Time.Now = at;
        await Store.AppendAsync(jobId, JobEventTypes.PlanCreated,
            new PlanCreated(1, new Plan([]), [], attempts), new EventScope(jobId, null));
    }

    public async Task PlanRejectedAsync(string jobId, DateTimeOffset at, params LeadUsage[] attempts)
    {
        Time.Now = at;
        await Store.AppendAsync(jobId, JobEventTypes.PlanRejected, new PlanRejected("bad", attempts), new EventScope(jobId, null));
    }

    public async Task RepairFinishedAsync(string jobId, int rung, string worker, long input, long output, decimal? cost, long durationMs, DateTimeOffset at)
    {
        Time.Now = at;
        await Store.AppendAsync(jobId, JobEventTypes.RepairFinished,
            new RepairFinished("subtask:s1", rung, 1, true, worker, new TokenUsage(input, 0, 0, output, 0), cost, durationMs, null),
            new EventScope(jobId, "s1"));
    }

    public async Task JobCreatedAsync(string jobId, DateTimeOffset at, LeadUsage? routerUsage)
    {
        Time.Now = at;
        var decision = new RouteDecision(true, "dsh", null, null, false, "r", routerUsage is null ? "rules" : "haiku", Usage: routerUsage);
        await Store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated("repo", "prompt", null, null, ["dsh"], "main", "abc", false, Decision: decision), new EventScope(jobId, null));
    }

    public async Task JobCompletedAsync(string jobId, bool planOnly, DateTimeOffset at)
    {
        Time.Now = at;
        await Store.AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(planOnly, [], []), new EventScope(jobId, null));
    }

    public async Task JobFailedAsync(string jobId, DateTimeOffset at)
    {
        Time.Now = at;
        await Store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed("boom", []), new EventScope(jobId, null));
    }

    public void Dispose() => _dir.Dispose();
}

public class StatsTests
{
    [Fact]
    public async Task Split_jobs_say_what_the_split_gave_and_what_was_lost()
    {
        var at = UsageEnv.Utc(2026, 3, 9);
        using var env = await UsageEnv.CreateAsync(at);
        var plan = new Plan([
            new Subtask("A", "A", "A", ["src/a.cs"], [], "done", "dsh"),
            new Subtask("B", "B", "B", ["src/b/"], [], "done", "dsh"),
            new Subtask("C", "C", "C", ["c.cs"], ["A"], "done", "dsh")]);

        async Task Add<T>(string job, string task, int second, string type, T payload, string? subtask = null)
        {
            env.Time.Now = at.AddSeconds(second);
            await env.Store.AppendAsync(task, type, payload, new EventScope(job, subtask));
        }

        // A (0-10 s) and B (0-20 s) run together, then C (10-20 s): 40 s of work in 20 s, with a longest chain of 20 s.
        async Task JobAsync(string job, bool ends)
        {
            await Add(job, job, 0, JobEventTypes.JobCreated, new JobCreated("repo", "prompt", null, null, ["dsh"], "main", "abc", false));
            await Add(job, job, 0, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [], []));
            foreach (var (id, from, to, file) in new[] { ("A", 0, 10, "src/a.cs"), ("B", 0, 20, "src/b/x.cs"), ("C", 10, 20, "other.cs") })
            {
                var task = job + id;
                await Add(job, job, from, JobEventTypes.SubtaskScheduled, new SubtaskScheduled(id, task, "dsh", "b", []));
                await Add(job, task, from, EventTypes.WorkerStarted, new WorkerStarted("dsh"), id);
                await Add(job, task, to, EventTypes.WorkerFinished, new WorkerFinished(0, null, (to - from) * 1000, false, false, null, 0.10m), id);
                await Add(job, task, to, EventTypes.ChangesCommitted, new ChangesCommitted("c" + id, [file]), id);
                await Add(job, task, to, EventTypes.TaskCompleted, new TaskCompleted(true), id);
            }
            if (ends)
                await Add(job, job, 30, JobEventTypes.JobCompleted, new JobCompleted(false, ["A", "B", "C"], [], "b", "c"));
            else
                await Add(job, job, 30, JobEventTypes.JobFailed, new JobFailed("tests", ["A", "B", "C"]));
        }

        await JobAsync("ok", true);
        await JobAsync("ko", false);

        var r = await new StatsService(env.Store, Options.Create(new CapatazOptions()))
            .GetAsync(UsageEnv.Utc(2026, 3, 1, 0), UsageEnv.Utc(2026, 4, 1, 0), default);

        // Of the files, only the one of C was not declared by its subtask.
        Assert.Equal(new SwarmStats(2, 6, 2, 2, Ready: 6, Lost: 3, FailedAtJoin: 1, Changed: 6, OutOfScope: 2, Accepted: 1, CostPerAccepted: 0.60m), r.Swarm);
    }

    [Fact]
    public async Task Spend_by_activity_counts_every_call_once_including_jobs_created_before_the_period()
    {
        var before = UsageEnv.Utc(2026, 2, 28);
        var at = UsageEnv.Utc(2026, 3, 9);
        using var env = await UsageEnv.CreateAsync(before);
        var created = new JobCreated("repo", "prompt", null, null, ["dsh"], "main", "abc", false);
        async Task Create(string id, JobCreated job) =>
            await env.Store.AppendAsync(id, JobEventTypes.JobCreated, job, new EventScope(id, null));

        await Create("chat", created with { Chat = true, Question = true });
        await Create("question", created with { Question = true });
        await Create("plan", created with { PlanOnly = true });
        await Create("change", created with { PlanOnly = true });
        await env.PlanCreatedAsync("chat", at, UsageEnv.Lead(1, 1, 0.01m, 100));
        await env.WorkerAsync("question", "read", "dsh", 2, 1, 0.02m, 100, at);
        await env.WorkerAsync("plan", "draft", "dsh", 4, 1, 0.04m, 100, at);
        await env.PlanCreatedAsync("change", at, UsageEnv.Lead(8, 1, 0.08m, 101));
        var scope = new EventScope("change", "s1");
        await env.Store.AppendAsync("change", JobEventTypes.PlanApproved, new PlanApproved(), new EventScope("change", null));
        await env.Store.AppendAsync("edit", EventTypes.WorkerStarted, new WorkerStarted("dsh", "fast"), scope);
        await env.Store.AppendAsync("edit", EventTypes.WorkerFinished,
            new WorkerFinished(0, new TokenUsage(16, 3, 5, 1, 0), 100, false, false, null, 0.16m), scope);
        await env.RepairFinishedAsync("change", 1, "dsh", 32, 1, 0.32m, 100, at);
        await env.Store.AppendAsync("loose", EventTypes.WorkerStarted, new WorkerStarted("dsh", "fast"));
        await env.Store.AppendAsync("loose", EventTypes.WorkerFinished, new WorkerFinished(0, null, 100, false, false, null));
        await env.PlanCreatedAsync("missing", at, UsageEnv.Lead(64, 1, 0.64m, 100));

        var report = await new StatsService(env.Store, Options.Create(new CapatazOptions()))
            .GetAsync(UsageEnv.Utc(2026, 3, 1, 0), UsageEnv.Utc(2026, 4, 1, 0), default);
        var activities = Assert.IsAssignableFrom<IReadOnlyList<ActivityStats>>(report.ByActivity);
        Assert.Equal(
            [
                ("conversation", 1, 1L), ("question", 1, 2L), ("planning", 2, 12L),
                ("code", 1, 48L), ("unclassified", 1, 64L),
            ],
            activities.Select(a => (a.Activity, a.Jobs, a.Totals.InputTokens)));
        Assert.Equal(100.5, activities.Single(a => a.Activity == "planning").AverageLatencyMs);
        var code = activities.Single(a => a.Activity == "code");
        Assert.Equal([("fast", 2), ("unknown", 1)], code.ByModel.Select(m => (m.Model, m.Totals.Calls)));
        Assert.Equal("m", Assert.Single(activities.Single(a => a.Activity == "conversation").ByModel).Model);

        var totals = activities.Select(a => a.Totals).ToList();
        Assert.Equal(report.Total, new Totals(totals.Sum(t => t.InputTokens), totals.Sum(t => t.OutputTokens),
            new CostPair(totals.Sum(t => t.Cost.MoneyUsd), totals.Sum(t => t.Cost.SubscriptionEquivalentUsd)),
            totals.Sum(t => t.DurationMs), totals.Sum(t => t.Calls), totals.Sum(t => t.CachedInputTokens),
            totals.Sum(t => t.CacheWriteInputTokens), totals.Sum(t => t.CallsWithoutUsage)));
    }

    [Fact]
    public async Task Spend_is_grouped_by_what_became_of_each_job()
    {
        var at = UsageEnv.Utc(2026, 3, 9);
        using var env = await UsageEnv.CreateAsync(at);

        async Task Add<T>(string job, string type, T payload, DateTimeOffset? when = null)
        {
            env.Time.Now = when ?? at;
            await env.Store.AppendAsync(job, type, payload, new EventScope(job, null));
        }

        async Task JobAsync(string job, decimal cost, bool question = false, string? continues = null, PairedRun? paired = null)
        {
            await Add(job, JobEventTypes.JobCreated, new JobCreated("repo", "prompt", null, null, ["dsh"], "main", "abc", false,
                Question: question, ContinuesFrom: continues, Paired: paired));
            await env.WorkerAsync(job, job + "-t", "dsh", 10, 5, cost, 100, at);
        }

        await JobAsync("merged", 0.01m);
        await env.JobCompletedAsync("merged", false, at);
        // The merge comes after the period and still counts.
        await Add("merged", JobEventTypes.JobMerged, new JobMerged("c", "cli"), UsageEnv.Utc(2026, 4, 5));

        await JobAsync("first", 0.02m);
        await env.JobCompletedAsync("first", false, at);
        await JobAsync("second", 0.04m, continues: "first");
        await env.JobCompletedAsync("second", false, at);
        await Add("second", JobEventTypes.JobMerged, new JobMerged("c", "ui"));

        await JobAsync("asked", 0.08m, question: true);
        await env.JobCompletedAsync("asked", false, at);
        await JobAsync("waiting", 0.16m);
        await env.JobCompletedAsync("waiting", false, at);
        await JobAsync("dropped", 0.32m);
        await env.JobCompletedAsync("dropped", false, at);
        await Add("dropped", JobEventTypes.JobDiscarded, new JobDiscarded([]));
        await JobAsync("broken", 0.64m);
        await env.JobFailedAsync("broken", at);
        await JobAsync("arm", 1.28m, paired: new PairedRun("set", "task", "a"));
        await env.JobCompletedAsync("arm", false, at);

        // A standalone task, with no job.
        await env.Store.AppendAsync("loose", EventTypes.WorkerStarted, new WorkerStarted("dsh"));
        await env.Store.AppendAsync("loose", EventTypes.WorkerFinished,
            new WorkerFinished(0, null, 100, false, false, null, 2.56m));

        var r = await new StatsService(env.Store, Options.Create(new CapatazOptions()))
            .GetAsync(UsageEnv.Utc(2026, 3, 1, 0), UsageEnv.Utc(2026, 4, 1, 0), default);

        var outcomes = Assert.IsAssignableFrom<IReadOnlyList<OutcomeStats>>(r.ByOutcome);
        Assert.Equal(
            [
                (JobOutcomes.Used, 3, 0.07m), (JobOutcomes.Answered, 1, 0.08m), (JobOutcomes.Pending, 1, 0.16m),
                (JobOutcomes.Discarded, 1, 0.32m), (JobOutcomes.Failed, 1, 0.64m), (JobOutcomes.Experiment, 1, 1.28m),
                (JobOutcomes.None, 0, 2.56m),
            ],
            outcomes.Select(o => (o.Outcome, o.Jobs, o.Totals.Cost.MoneyUsd)));
        Assert.Equal(r.Total.Cost.MoneyUsd, outcomes.Sum(o => o.Totals.Cost.MoneyUsd));
        Assert.Equal(r.Total.Calls, outcomes.Sum(o => o.Totals.Calls));

        var text = new StringWriter();
        Reports.WriteStats(text, r);
        Assert.Contains("by outcome:", text.ToString());
        Assert.Contains("used         jobs   3", text.ToString());
    }

    [Fact]
    public async Task A_question_about_a_change_does_not_decide_its_outcome()
    {
        var at = UsageEnv.Utc(2026, 3, 9);
        using var env = await UsageEnv.CreateAsync(at);
        env.Time.Now = at;

        async Task JobAsync(string job, decimal cost, string? continues = null, bool question = false)
        {
            await env.Store.AppendAsync(job, JobEventTypes.JobCreated, new JobCreated("repo", "prompt", null, null, ["dsh"], "main",
                "abc", false, Question: question, ContinuesFrom: continues), new EventScope(job, null));
            await env.WorkerAsync(job, job + "-t", "dsh", 10, 5, cost, 100, at);
            await env.JobCompletedAsync(job, false, at);
        }
        Task MergeAsync(string job) =>
            env.Store.AppendAsync(job, JobEventTypes.JobMerged, new JobMerged("c", "cli"), new EventScope(job, null));

        await JobAsync("waiting", 0.01m);
        await JobAsync("why", 0.02m, continues: "waiting", question: true);

        // The question comes between the change and the one that was merged.
        await JobAsync("draft", 0.04m);
        await JobAsync("how", 0.08m, continues: "draft", question: true);
        await JobAsync("final", 0.16m, continues: "how");
        await MergeAsync("final");

        // The question is asked after another job already continued the change.
        await JobAsync("base", 0.32m);
        await JobAsync("next", 0.64m, continues: "base");
        await MergeAsync("next");
        await JobAsync("late", 1.28m, continues: "base", question: true);

        var r = await new StatsService(env.Store, Options.Create(new CapatazOptions()))
            .GetAsync(UsageEnv.Utc(2026, 3, 1, 0), UsageEnv.Utc(2026, 4, 1, 0), default);

        Assert.Equal(
            [(JobOutcomes.Used, 5, 1.24m), (JobOutcomes.Answered, 2, 1.30m), (JobOutcomes.Pending, 1, 0.01m)],
            r.ByOutcome!.Select(o => (o.Outcome, o.Jobs, o.Totals.Cost.MoneyUsd)));
    }

    [Fact]
    public async Task A_dsh_lead_is_reported_as_money()
    {
        using var env = await UsageEnv.CreateAsync(UsageEnv.Utc(2026, 3, 1));
        await env.PlanCreatedAsync("j1", UsageEnv.Utc(2026, 3, 9), UsageEnv.Lead(100, 50, 0.12m, 1000) with { Provider = "dsh" });

        var stats = new StatsService(env.Store, Options.Create(new CapatazOptions()));
        var r = await stats.GetAsync(UsageEnv.Utc(2026, 3, 1, 0), UsageEnv.Utc(2026, 4, 1, 0), default);

        var lead = Assert.Single(r.ByWorker);
        Assert.Equal("dsh-lead", lead.Worker);
        Assert.True(lead.Paid);
        Assert.Equal(new CostPair(0.12m, 0m), lead.Totals.Cost);
    }

    [Fact]
    public async Task Aggregates_a_fixed_event_set_into_exact_totals()
    {
        using var env = await UsageEnv.CreateAsync(UsageEnv.Utc(2026, 3, 1));
        var d1 = UsageEnv.Utc(2026, 3, 9, 10);
        var d2 = UsageEnv.Utc(2026, 3, 10, 11);

        // Outside the requested range.
        await env.PlanCreatedAsync("old", UsageEnv.Utc(2026, 2, 28), UsageEnv.Lead(9999, 9999, 9.99m, 9999));
        await env.JobCompletedAsync("old", false, UsageEnv.Utc(2026, 2, 28));

        // Day 1: approved job with dsh (money) and codex (subscription).
        await env.PlanCreatedAsync("j1", d1, UsageEnv.Lead(100, 50, 0.10m, 1000));
        await env.WorkerAsync("j1", "t1", "dsh", 1000, 200, 0.02m, 5000, d1);
        await env.WorkerAsync("j1", "t2", "codex", 500, 100, null, 3000, d1);
        await env.JobCompletedAsync("j1", false, d1);

        // Day 2: rejected plan then failed job; an approved job with repair and escalation; a plan-only job.
        await env.PlanRejectedAsync("j2", d2, UsageEnv.Lead(10, 5, 0.01m, 500), UsageEnv.Lead(20, 10, 0.02m, 600));
        await env.JobFailedAsync("j2", d2);
        await env.PlanCreatedAsync("j3", d2, UsageEnv.Lead(200, 100, 0.20m, 2000));
        await env.WorkerAsync("j3", "t3", "dsh", 2000, 400, 0.04m, 6000, d2);
        await env.RepairFinishedAsync("j3", 1, "dsh", 100, 10, 0.01m, 700, d2);
        await env.RepairFinishedAsync("j3", 2, "claude", 300, 30, 0.30m, 4000, d2);
        await env.JobCompletedAsync("j3", false, d2);
        await env.PlanCreatedAsync("j4", d2, UsageEnv.Lead(10, 5, 0.05m, 300));
        await env.JobCompletedAsync("j4", true, d2);

        var stats = new StatsService(env.Store, Options.Create(new CapatazOptions()));
        var r = await stats.GetAsync(UsageEnv.Utc(2026, 3, 1, 0), UsageEnv.Utc(2026, 4, 1, 0), default);

        Assert.Equal(3, r.Jobs);
        Assert.Equal(2, r.Approved);
        Assert.Equal(2.0 / 3.0, r.ApprovalRate, 6);

        Assert.Equal(new Totals(4240, 910, new CostPair(0.07m, 0.68m), 23100, 10), r.Total);
        Assert.Equal(new Totals(340, 170, new CostPair(0m, 0.38m), 4400, 5), r.ByRole.Lead);
        Assert.Equal(new Totals(3600, 710, new CostPair(0.07m, 0m), 14700, 4), r.ByRole.Workers);
        Assert.Equal(new Totals(300, 30, new CostPair(0m, 0.30m), 4000, 1), r.ByRole.Escalation);

        Assert.Equal(["claude", "codex", "dsh", "lead"], r.ByWorker.Select(w => w.Worker));
        Assert.Equal([false, false, true, false], r.ByWorker.Select(w => w.Paid));
        Assert.Equal(new Totals(3100, 610, new CostPair(0.07m, 0m), 11700, 3), r.ByWorker.Single(w => w.Worker == "dsh").Totals);
        Assert.Equal(new Totals(500, 100, new CostPair(0m, 0m), 3000, 1), r.ByWorker.Single(w => w.Worker == "codex").Totals);
        Assert.Equal(new Totals(300, 30, new CostPair(0m, 0.30m), 4000, 1), r.ByWorker.Single(w => w.Worker == "claude").Totals);

        Assert.Equal(["2026-03-09", "2026-03-10"], r.ByDay.Select(d => d.Date));
        Assert.Equal(new DayStats("2026-03-09", new Totals(1600, 350, new CostPair(0.02m, 0.10m), 9000, 3), 1), r.ByDay[0]);
        Assert.Equal(new DayStats("2026-03-10", new Totals(2640, 560, new CostPair(0.05m, 0.58m), 14100, 7), 2), r.ByDay[1]);
    }

    [Fact]
    public async Task Codex_lead_plan_is_not_a_claude_call_and_lead_stats_aggregate()
    {
        using var env = await UsageEnv.CreateAsync(UsageEnv.Utc(2026, 3, 1));
        var d = UsageEnv.Utc(2026, 3, 9, 10);
        await env.PlanCreatedAsync("j1", d,
            new LeadUsage(new TokenUsage(100, 40, 10, 50, 0), 0.10m, 1000, "sonnet", true, 5, "claude"),
            new LeadUsage(new TokenUsage(100, 60, 20, 50, 0), 0.20m, 1000, "opus", true, 7));
        await env.PlanCreatedAsync("j2", d,
            new LeadUsage(new TokenUsage(30, 0, 0, 10, 0), 0m, 500, "gpt-5", false, null, "codex"));

        var stats = new StatsService(env.Store, Options.Create(new CapatazOptions()));
        var r = await stats.GetAsync(UsageEnv.Utc(2026, 3, 1, 0), UsageEnv.Utc(2026, 4, 1, 0), default);

        Assert.Equal(2, r.ByWorker.Single(w => w.Worker == "lead").Totals.Calls);
        Assert.Equal(1, r.ByWorker.Single(w => w.Worker == "codex-lead").Totals.Calls);

        var lead = Assert.IsType<LeadStats>(r.Lead);
        Assert.Equal(3, lead.Plans);
        Assert.Equal(12, lead.Turns);
        Assert.Equal(100, lead.CacheReadTokens);
        Assert.Equal(30, lead.CacheWriteTokens);
        Assert.Equal(1, lead.CodexPlans);
        Assert.Equal(1, lead.PlansByModel["sonnet"]);
        Assert.Equal(1, lead.PlansByModel["opus"]);
        Assert.False(lead.PlansByModel.ContainsKey("gpt-5"));
    }

    [Fact]
    public async Task Router_usage_and_claude_workers_count_as_claude_calls_but_not_as_plans()
    {
        using var env = await UsageEnv.CreateAsync(UsageEnv.Utc(2026, 3, 1));
        var d = UsageEnv.Utc(2026, 3, 9, 10);
        await env.JobCreatedAsync("j1", d, UsageEnv.Lead(10, 5, 0.01m, 300));
        await env.JobCreatedAsync("j2", d, null);
        await env.WorkerAsync("j1", "t1", "claude", 100, 20, 0.10m, 1000, d);
        await env.WorkerAsync("j2", "t2", "dsh", 100, 20, 0.02m, 1000, d);

        var stats = new StatsService(env.Store, Options.Create(new CapatazOptions()));
        var r = await stats.GetAsync(UsageEnv.Utc(2026, 3, 1, 0), UsageEnv.Utc(2026, 4, 1, 0), default);
        env.Time.Now = d;
        var guard = Build.BudgetGuard(env.Store, Options.Create(new CapatazOptions()), env.Time);
        var status = await guard.GetStatusAsync(null, default);

        Assert.Null(r.Lead);
        Assert.Equal(new Totals(10, 5, new CostPair(0m, 0.01m), 300, 1), r.ByWorker.Single(w => w.Worker == "router").Totals);
        Assert.Equal(2, status.ClaudeCallsToday);
    }

    [Fact]
    public async Task Route_stats_count_calls_divergences_and_reasons()
    {
        using var env = await UsageEnv.CreateAsync(UsageEnv.Utc(2026, 3, 1));
        env.Time.Now = UsageEnv.Utc(2026, 3, 9, 10);
        var scope = new EventScope("j1", null);
        var sub = new EventScope("j1", "s1");

        await env.Store.AppendAsync("j1", JobEventTypes.PlanRequested,
            new PlanRequested(1, "claude", true, null,
                new RouteResolution("lead", "claude", "sonnet", null, "claude", "sonnet", null, RouteReasons.Plan)), scope);
        await env.Store.AppendAsync("j1", JobEventTypes.SubtaskScheduled,
            new SubtaskScheduled("s1", "t1", "codex", "b", [],
                new RouteResolution("subtask", "dsh", null, null, "codex", null, null, RouteReasons.BudgetSwap)), sub);
        await env.Store.AppendAsync("j1", JobEventTypes.RepairStarted,
            new RepairStarted("subtask:s1", 1, 1, "dsh", "test_failed",
                new RouteResolution("repair", "dsh", null, "low", "dsh", null, "high", RouteReasons.Repair)), sub);
        // An event without a route (written before routes were recorded) is not counted.
        await env.Store.AppendAsync("j1", JobEventTypes.SubtaskScheduled,
            new SubtaskScheduled("s2", "t2", "dsh", "b2", []), new EventScope("j1", "s2"));

        var stats = new StatsService(env.Store, Options.Create(new CapatazOptions()));
        var r = await stats.GetAsync(UsageEnv.Utc(2026, 3, 1, 0), UsageEnv.Utc(2026, 4, 1, 0), default);

        var routes = Assert.IsType<RouteStats>(r.Routes);
        Assert.Equal(3, routes.Calls);
        Assert.Equal(2, routes.Diverged);
        Assert.Equal(3, routes.ByReason.Count);
        Assert.Equal(1, routes.ByReason[RouteReasons.Plan]);
        Assert.Equal(1, routes.ByReason[RouteReasons.BudgetSwap]);
        Assert.Equal(1, routes.ByReason[RouteReasons.Repair]);
        Assert.Equal(0, r.Total.Calls);

        var text = new StringWriter();
        Reports.WriteStats(text, r);
        Assert.Contains("routes: 3 call(s), 2 diverged; by reason: budget_swap 1, plan 1, repair 1", text.ToString());
    }

    [Fact]
    public void Status_prints_one_line_per_divergent_route()
    {
        var job = new JobState
        {
            Id = "j1", Status = JobStatus.Completed, RepoPath = "repo", Prompt = "prompt", AllowedWorkers = ["dsh"],
            BaseRef = "main", BaseCommit = "abc", Tokens = new TokenUsage(0, 0, 0, 0, 0),
            Routes =
            [
                new JobRoute("lead", new RouteResolution("lead", "claude", "sonnet", null, "claude", "sonnet", null, RouteReasons.Plan)),
                new JobRoute("subtask:s1", new RouteResolution("subtask", "dsh", "flash", null, "codex", null, "low", RouteReasons.Quota)),
            ],
        };

        var text = new StringWriter();
        Reports.WriteJobDetail(text, job);

        var line = Assert.Single(text.ToString().Split('\n'), l => l.Contains("route:"));
        Assert.Equal("  route:     subtask:s1: dsh flash → codex low · quota", line.TrimEnd('\r'));
    }

    [Fact]
    public async Task Totals_include_cache_tokens_and_count_calls_without_usage()
    {
        using var env = await UsageEnv.CreateAsync(UsageEnv.Utc(2026, 3, 1));
        var d = UsageEnv.Utc(2026, 3, 9, 10);
        await env.PlanCreatedAsync("j1", d, new LeadUsage(new TokenUsage(100, 40, 10, 50, 0), 0.10m, 1000, "sonnet", true));

        env.Time.Now = d;
        var first = new EventScope("j1", "t1");
        await env.Store.AppendAsync("t1", EventTypes.WorkerStarted, new WorkerStarted("dsh"), first);
        await env.Store.AppendAsync("t1", EventTypes.WorkerFinished,
            new WorkerFinished(0, new TokenUsage(1000, 600, 70, 200, 0), 5000, false, false, null, 0.02m), first);
        var second = new EventScope("j1", "t2");
        await env.Store.AppendAsync("t2", EventTypes.WorkerStarted, new WorkerStarted("codex"), second);
        await env.Store.AppendAsync("t2", EventTypes.WorkerFinished,
            new WorkerFinished(1, null, 3000, false, false, null, null), second);

        var stats = new StatsService(env.Store, Options.Create(new CapatazOptions()));
        var r = await stats.GetAsync(UsageEnv.Utc(2026, 3, 1, 0), UsageEnv.Utc(2026, 4, 1, 0), default);

        Assert.Equal(new Totals(1100, 250, new CostPair(0.02m, 0.10m), 9000, 3, 640, 80, 1), r.Total);
        Assert.Equal(new Totals(100, 50, new CostPair(0m, 0.10m), 1000, 1, 40, 10), r.ByRole.Lead);
        Assert.Equal(new Totals(1000, 200, new CostPair(0.02m, 0m), 8000, 2, 600, 70, 1), r.ByRole.Workers);
        Assert.Equal(new Totals(0, 0, new CostPair(0m, 0m), 3000, 1, CallsWithoutUsage: 1), r.ByWorker.Single(w => w.Worker == "codex").Totals);

        var text = new StringWriter();
        Reports.WriteStats(text, r);
        var lines = text.ToString().Split('\n');
        var total = Assert.Single(lines, l => l.StartsWith("  total:", StringComparison.Ordinal));
        Assert.Contains("cache read 640, write 80", total);
        Assert.Contains("1 without usage data", total);
        var lead = Assert.Single(lines, l => l.StartsWith("  lead:       ", StringComparison.Ordinal));
        Assert.DoesNotContain("without usage data", lead);
    }

    [Fact]
    public async Task Empty_range_yields_zeroes()
    {
        using var env = await UsageEnv.CreateAsync(UsageEnv.Utc(2026, 3, 1));
        var stats = new StatsService(env.Store, Options.Create(new CapatazOptions()));
        var r = await stats.GetAsync(UsageEnv.Utc(2026, 3, 1, 0), UsageEnv.Utc(2026, 4, 1, 0), default);

        Assert.Equal(0, r.Jobs);
        Assert.Equal(0.0, r.ApprovalRate);
        Assert.Equal(new Totals(0, 0, new CostPair(0m, 0m), 0, 0), r.Total);
        Assert.Empty(r.ByWorker);
        Assert.Empty(r.ByDay);
        Assert.Null(r.Routes);
    }

    [Fact]
    public async Task Stats_count_the_latest_review_of_each_job_and_the_false_green_rate()
    {
        using var env = await UsageEnv.CreateAsync(UsageEnv.Utc(2026, 3, 10));
        async Task ReviewAsync(string job, string verdict, DateTimeOffset at)
        {
            env.Time.Now = at;
            await env.Store.AppendAsync(job, JobEventTypes.JobReviewed, new JobReviewed(verdict), new EventScope(job, null));
        }
        await ReviewAsync("j1", ReviewVerdicts.Correct, UsageEnv.Utc(2026, 3, 2));
        await ReviewAsync("j1", ReviewVerdicts.Wrong, UsageEnv.Utc(2026, 3, 3));
        await ReviewAsync("j2", ReviewVerdicts.Partial, UsageEnv.Utc(2026, 3, 4));
        await ReviewAsync("j3", ReviewVerdicts.Correct, UsageEnv.Utc(2026, 3, 5));
        await ReviewAsync("j4", ReviewVerdicts.Correct, UsageEnv.Utc(2026, 3, 6));
        // Outside the period.
        await ReviewAsync("j5", ReviewVerdicts.Wrong, UsageEnv.Utc(2026, 4, 2));

        var stats = new StatsService(env.Store, Options.Create(new CapatazOptions()));
        var r = await stats.GetAsync(UsageEnv.Utc(2026, 3, 1, 0), UsageEnv.Utc(2026, 4, 1, 0), default);

        Assert.Equal(new ReviewStats(4, 2, 1, 1, 0.25), r.Reviews);
        var text = new StringWriter();
        Reports.WriteStats(text, r);
        Assert.Contains("reviewed by hand: 4 (correct 2, wrong 1, partial 1), false green 25%", text.ToString());

        var none = await stats.GetAsync(UsageEnv.Utc(2026, 5, 1, 0), UsageEnv.Utc(2026, 6, 1, 0), default);
        Assert.Null(none.Reviews);
    }

    [Theory]
    [InlineData("certo", "correct")]
    [InlineData("WRONG", "wrong")]
    [InlineData("parcial", "partial")]
    [InlineData("maybe", null)]
    public void Review_verdicts_accept_english_and_portuguese(string word, string? expected) =>
        Assert.Equal(expected, ReviewVerdicts.Parse(word));

    [Fact]
    public void Review_command_takes_an_id_a_verdict_and_a_note()
    {
        var parsed = CliArgs.Parse(["review", "abc", "errado", "--note", "missed a case"]);
        Assert.Null(parsed.Error);
        Assert.Equal(["abc", "errado"], parsed.Positionals);
        Assert.Equal("missed a case", parsed.Get("note"));
        Assert.NotNull(CliArgs.Parse(["list", "--note", "x"]).Error);
    }
}
