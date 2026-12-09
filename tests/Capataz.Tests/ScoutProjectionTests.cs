using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class ScoutProjectionTests
{
    private const string J = "job-scout";
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static long _id;

    private static TaskEvent E(string type, object payload, int sec, string? subtaskId = null) =>
        new(++_id, J, (int)_id, type, T0.AddSeconds(sec),
            JsonSerializer.SerializeToElement(payload, CapatazJson.Options), J, subtaskId);

    private static TaskEvent Created(bool scout) =>
        E(JobEventTypes.JobCreated,
            new JobCreated("C:/repo", "do it", "dotnet test", null, ["dsh"], "HEAD", "abc", false, Scout: scout), 0);

    [Theory]
    [InlineData(null, false, null, false, false)]
    [InlineData(null, true, null, false, true)]
    [InlineData(false, true, null, false, false)]
    [InlineData(true, false, null, false, true)]
    [InlineData(true, true, 2, false, false)]
    [InlineData(true, true, null, true, false)]
    [InlineData(null, true, 3, false, false)]
    public void Scout_decision(bool? requested, bool enabled, int? race, bool question, bool expected) =>
        Assert.Equal(expected, JobService.ResolveScout(requested, enabled, race, question));

    [Fact]
    public void Scout_flag_is_projected()
    {
        Assert.True(JobProjection.Fold([Created(true)], T0).Scout);
        Assert.False(JobProjection.Fold([Created(false)], T0).Scout);
    }

    [Fact]
    public void Scout_cost_enters_the_total_and_its_own_role()
    {
        var s = JobProjection.Fold([
            Created(true),
            E(JobEventTypes.ScoutFinished, new ScoutFinished("s1", "dsh", true, 3, 0.25m, 1200, null), 1, "s1"),
            E(JobEventTypes.ScoutFinished, new ScoutFinished("s2", "dsh", false, 0, 0.5m, 800, "timeout"), 2, "s2"),
        ], T0.AddMinutes(1));

        Assert.Equal(0.75m, s.CostByRole.Scout);
        Assert.Equal(0.75m, s.EstimatedCostUsd);
        Assert.Equal(2, s.Scouts.Count);
    }

    [Fact]
    public void Wave_review_is_projected()
    {
        var s = JobProjection.Fold([
            Created(false),
            E(JobEventTypes.WaveReviewed, new WaveReviewed("s1", "codex", 2, true, null), 1, "s1"),
        ], T0.AddMinutes(1));

        var review = Assert.Single(s.WaveReviews);
        Assert.Equal(2, review.Blocking);
        Assert.True(review.Repaired);
        Assert.Equal(0m, s.EstimatedCostUsd);
    }
}
