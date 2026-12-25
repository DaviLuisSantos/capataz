using Capataz.Core.Stats;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public sealed class GoldenEvalTests
{
    private static GoldenRunTask Work(int? calls, decimal? cost = 1m) =>
        new("g01", "job", true,
            calls is { } n ? [new TrajectorySummary(n, 1, 1, 0, 0, 1, 0, 0, 0, 0)] : [],
            cost);

    private static GoldenEvalReport Eval(GoldenRunTask now, GoldenRunTask? before) =>
        GoldenEval.Build("golden-b", before is null ? null : "golden-a", [now], before is null ? [] : [before], 10);

    [Fact]
    public void A_run_like_the_baseline_keeps_the_full_score()
    {
        var report = Eval(Work(10), Work(10));

        Assert.Equal((100d, 100d, 0d), (report.Score!.Value, report.BaselineScore!.Value, report.DropPoints!.Value));
        Assert.False(report.Regressed);
    }

    [Fact]
    public void Many_more_steps_than_the_baseline_are_a_regression()
    {
        var report = Eval(Work(40), Work(10));

        Assert.Equal(85, report.Score!.Value, 6);
        Assert.Equal(15, report.DropPoints!.Value, 6);
        Assert.True(report.Regressed);
    }

    [Fact]
    public void A_task_that_got_better_makes_up_for_one_that_got_worse()
    {
        GoldenRunTask Task(string id, int calls) => Work(calls) with { Task = id };

        var report = GoldenEval.Build("golden-b", "golden-a", [Task("g01", 40), Task("g02", 10)], [Task("g01", 10), Task("g02", 40)], 10);

        Assert.Equal(0, report.DropPoints!.Value, 6);
        Assert.False(report.Regressed);
    }

    [Fact]
    public void Without_a_baseline_or_a_log_nothing_is_taken_off()
    {
        var alone = Eval(Work(40), null);
        var noLog = Eval(Work(null, cost: null), Work(10));

        Assert.Equal((100d, (double?)null), (alone.Score!.Value, alone.DropPoints));
        Assert.Equal((100d, 0), (noLog.Score!.Value, noLog.Tasks[0].ToolCalls));
        Assert.False(noLog.Regressed);
    }
}
