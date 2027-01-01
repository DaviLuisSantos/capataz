using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class DeliveryStatsTests
{
    private static readonly JobCreated Change = new("repo", "do it", null, null, ["fake"], "main", "abc", false);

    [Fact]
    public async Task Says_which_changes_came_right_the_first_time_and_which_needed_help()
    {
        using var env = await UsageEnv.CreateAsync(UsageEnv.Utc(2026, 3, 10));
        var start = UsageEnv.Utc(2026, 3, 2);
        Task Write<T>(string job, int minute, string type, T payload, string? task = null)
        {
            env.Time.Now = start.AddMinutes(minute);
            return env.Store.AppendAsync(task ?? job, type, payload, new EventScope(job, null));
        }
        async Task JobAsync(string job, int minutes, Func<Task>? during = null, JobCreated? created = null, string? verdict = null)
        {
            await Write(job, 0, JobEventTypes.JobCreated, created ?? Change);
            await (during?.Invoke() ?? Task.CompletedTask);
            await Write(job, minutes, JobEventTypes.JobCompleted, new JobCompleted(false, [], [], "b", "c"));
            if (verdict is not null)
                // After the period: it still counts.
                await Write(job, 60 * 24 * 40, JobEventTypes.JobReviewed, new JobReviewed(verdict));
        }

        await JobAsync("clean", 10, verdict: ReviewVerdicts.Correct);
        // The server went down and resumed it: nobody helped, nothing was redone.
        await JobAsync("restarted", 20, async () =>
        {
            await Write("restarted", 1, JobEventTypes.JobFailed, new JobFailed(JobRunner.ShutdownReason, []));
            await Write("restarted", 2, JobEventTypes.JobResumed, new JobResumed([]));
        });
        // Repaired by itself, in the worktree of its task.
        await JobAsync("repaired", 30, async () =>
        {
            await Write("repaired", 1, EventTypes.TaskCreated, new TaskCreated("repo", "do it", "fake", null, 60, "main", "abc"), "t1");
            await env.Store.AppendAsync("t1", EventTypes.WarmRepairStarted, new WarmRepairStarted(1, "test", []));
        }, verdict: ReviewVerdicts.Wrong);
        await JobAsync("resumed", 40, async () =>
        {
            await Write("resumed", 1, JobEventTypes.JobFailed, new JobFailed("tests failed", []));
            await Write("resumed", 2, JobEventTypes.JobResumed, new JobResumed([]));
        });
        await JobAsync("steered", 50, () => Write("steered", 1, JobEventTypes.SubtaskSteered, new SubtaskSteered("A", "t", "like this", "x")));
        await JobAsync("question", 60, created: Change with { Question = true });

        var report = await new StatsService(env.Store, Options.Create(new CapatazOptions()))
            .GetAsync(UsageEnv.Utc(2026, 3, 1, 0), UsageEnv.Utc(2026, 4, 1, 0), default);
        var d = report.Delivery!;

        Assert.Equal((5, 3, 2, 1, 30d), (d.Jobs, d.FirstTry, d.Helped, d.Repairs, d.MedianMinutes));
        Assert.Equal((1, 1), (d.ReviewedRight, d.ReviewedWrong));
        Assert.Equal(
            [new(DeliveryMetrics.FirstTry, 1, 0), new(DeliveryMetrics.Helped, 0, 0), new(DeliveryMetrics.Repairs, 0, 1), new(DeliveryMetrics.Minutes, 10, 30)],
            d.Checks!);
        var text = new StringWriter();
        Reports.WriteStats(text, report);
        Assert.Contains("right the first time 3 (60%), with help 2 (40%), 0.2 repairs per job, median 30 min", text.ToString());
        Assert.Contains("right the first time: 100% against 0%", text.ToString());
    }
}
