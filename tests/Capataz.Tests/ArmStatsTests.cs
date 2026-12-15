using Capataz.Core.Stats;

namespace Capataz.Tests;

public sealed class ArmStatsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    private static ArmObservation Obs(bool success, double ageDays = 0, string kind = "change", string repo = "r1",
        decimal? cost = null, long durationMs = 1000) =>
        new("dsh", "dsh", null, kind, repo, success, cost, durationMs, Now.AddDays(-ageDays));

    [Fact]
    public void Arm_ids_round_trip()
    {
        Assert.Equal("dsh", ArmIds.Of("DSH", null));
        Assert.Equal("antigravity:gemini-4", ArmIds.Of("Antigravity", "Gemini-4"));
        Assert.Equal(("dsh", (string?)null), ArmIds.Parse("dsh"));
        Assert.Equal(("antigravity", (string?)"qwen:7b"), ArmIds.Parse("antigravity:qwen:7b"));
    }

    [Fact]
    public void Efforts_are_counted_apart_and_leave_the_arm_alone()
    {
        var plain = new[] { Obs(true), Obs(false), Obs(true, ageDays: 21) };
        var stats = ScopedArmStats.Build([plain[0] with { Effort = "High" }, plain[1] with { Effort = "low" }, plain[2]], Now, 21);

        Assert.Equal(ScopedArmStats.Build(plain, Now, 21).Get("dsh", "kind:change"), stats.Get("dsh", "kind:change"));
        Assert.Equal((1, 0), stats.GetEffort("dsh", "high", "kind:change"));
        Assert.Equal((0, 1), stats.GetEffort("dsh", "LOW", "kind:change"));
        Assert.Equal((0, 0), stats.GetEffort("dsh", "medium", "kind:change"));
        // A model without runs of its own reads the worker's, as the arm counts do.
        Assert.Equal((1, 0), stats.GetEffort("dsh:pro", "high", "kind:change"));
    }

    [Fact]
    public void Weight_halves_every_half_life()
    {
        Assert.Equal(1, ArmStatistics.Decay(TimeSpan.Zero, 21), 6);
        Assert.Equal(0.5, ArmStatistics.Decay(TimeSpan.FromDays(21), 21), 6);
        Assert.Equal(0.25, ArmStatistics.Decay(TimeSpan.FromDays(42), 21), 6);
        Assert.Equal(1, ArmStatistics.Decay(TimeSpan.FromDays(-1), 21), 6);
        Assert.Equal(1, ArmStatistics.Decay(TimeSpan.FromDays(100), 0), 6);
    }

    [Fact]
    public void Wilson_of_three_out_of_three()
    {
        var (low, high) = ArmStatistics.Wilson(3, 3);

        Assert.Equal(0.44, low, 2);
        Assert.Equal(1.00, high, 2);
        Assert.Equal((0, 1), ArmStatistics.Wilson(0, 0));
    }

    [Fact]
    public void Counts_are_kept_per_scope_and_decayed()
    {
        var stats = ScopedArmStats.Build(
            [Obs(true), Obs(false, ageDays: 21), Obs(true, kind: "question"), Obs(false, repo: "r2")], Now, 21);

        AssertCounts(stats.Get("dsh", "global"), 2, 1.5);
        AssertCounts(stats.Get("dsh", "kind:change"), 1, 1.5);
        AssertCounts(stats.Get("dsh", "kind:question"), 1, 0);
        AssertCounts(stats.Get("dsh", "repo:r1|kind:change"), 1, 0.5);
        AssertCounts(stats.Get("dsh", "repo:r2|kind:change"), 0, 1);
        AssertCounts(stats.Get("codex", "global"), 0, 0);
    }

    [Fact]
    public void Means_ignore_runs_without_cost_and_weigh_by_age()
    {
        var stats = ScopedArmStats.Build(
            [Obs(true, cost: 0.3m, durationMs: 3000), Obs(true, ageDays: 21, cost: 0.6m, durationMs: 6000), Obs(true, durationMs: 3000)],
            Now, 21);

        Assert.Equal(0.4, stats.MeanCostUsd("dsh"), 6);
        Assert.Equal(3.6, stats.MeanDurationSec("dsh"), 6);
        Assert.Equal(0, stats.MeanCostUsd("codex"));
        Assert.Equal(0, stats.MeanDurationSec("codex"));
    }

    [Fact]
    public void Repo_key_ignores_case_and_trailing_separator()
    {
        var path = Path.Combine(Path.GetTempPath(), "Some Repo");

        Assert.Equal(ArmStatistics.RepoKey(path), ArmStatistics.RepoKey(path.ToUpperInvariant() + Path.DirectorySeparatorChar));
        Assert.EndsWith("some repo", ArmStatistics.RepoKey(path));
    }

    private static void AssertCounts((double S, double F) actual, double s, double f)
    {
        Assert.Equal(s, actual.S, 6);
        Assert.Equal(f, actual.F, 6);
    }
}
