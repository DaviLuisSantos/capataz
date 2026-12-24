using Capataz.Core;
using Capataz.Core.Contracts;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

/// <summary>The split of a plan: what the history says goes together, and when it is worth it.</summary>
public class SwarmPlanTests
{
    private static Subtask S(string id, string file, string worker, params string[] dependsOn) =>
        new(id, $"Title {id}", $"Do {id}", [file], dependsOn, "done", worker);

    /// <summary>a.cs and b.cs always change together; hub.cs changes with one file of each of twelve folders.</summary>
    private static CouplingMap History() => new(
        [
            .. Enumerable.Repeat<string[]>(["src/a.cs", "src/b.cs"], 5),
            .. Enumerable.Range(0, 12).Select(i => new[] { "hub.cs", $"area{i}/file.cs" }),
        ], null);

    [Fact]
    public void The_history_gives_the_central_file_and_the_coupled_pair()
    {
        var map = History();

        Assert.Equal(["hub.cs"], map.Central);
        Assert.True(map.Coupled("src/B.cs", "src/a.cs"));
        Assert.False(map.Coupled("hub.cs", "area1/file.cs"));
        Assert.False(map.Coupled("src/a.cs", "src/never-seen.cs"));
    }

    [Fact]
    public void Coupled_subtasks_run_one_after_the_other_and_the_others_stay_parallel()
    {
        var plan = new Plan([S("A", "src/a.cs", "w1"), S("B", "src/b.cs", "w1"), S("C", "other/c.cs", "w1")]);

        var (ordered, added) = PartitionCheck.Order(plan, History());

        Assert.Equal(new AddedDependency("B", "A", "src/a.cs", "src/b.cs"), Assert.Single(added));
        Assert.Equal([[], ["A"], []], ordered.Subtasks.Select(s => s.DependsOn));
    }

    [Theory]
    [InlineData("auto", 4, false, 2, true, SwarmReasons.Split, 4)]
    [InlineData("auto", 4, true, 2, true, SwarmReasons.LowSpeedup, 1)]
    [InlineData("auto", 2, false, 2, true, SwarmReasons.FewSubtasks, 1)]
    [InlineData("auto", 4, false, 2, false, SwarmReasons.NoTests, 1)]
    [InlineData("auto", 4, false, 1, true, SwarmReasons.OneWorker, 1)]
    [InlineData("on", 2, false, 1, false, SwarmReasons.Split, 2)]
    public void The_gate_splits_only_when_it_is_worth_it(
        string mode, int count, bool chained, int slots, bool tested, string reason, int parallel)
    {
        var plan = new Plan([.. Enumerable.Range(0, count).Select(i =>
            S($"S{i}", $"f{i}.cs", "w1", chained && i > 0 ? [$"S{i - 1}"] : []))]);

        var (result, decision) = SwarmGate.Decide(plan, mode, new Dictionary<string, long>(), slots, tested, new SwarmOptions());

        Assert.Equal((reason, parallel, reason == SwarmReasons.Split), (decision.Reason, decision.Workers, decision.Split));
        Assert.Equal(decision.Split ? plan.Subtasks.Count(s => s.DependsOn.Count == 0) : 1, result.Subtasks.Count(s => s.DependsOn.Count == 0));
    }

    [Fact]
    public void One_long_subtask_leaves_little_to_gain()
    {
        var plan = new Plan([S("A", "a.cs", "slow"), S("B", "b.cs", "fast"), S("C", "c.cs", "fast")]);
        var durations = new Dictionary<string, long> { ["slow"] = 100_000, ["fast"] = 10_000 };

        var (result, decision) = SwarmGate.Decide(plan, "auto", durations, 2, true, new SwarmOptions());

        Assert.Equal((SwarmReasons.LowSpeedup, 1.2), (decision.Reason, decision.Speedup));
        Assert.Equal([[], ["A"], ["B"]], result.Subtasks.Select(s => s.DependsOn));
    }
}
