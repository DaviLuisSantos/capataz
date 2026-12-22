using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class VisualFoldTests
{
    private static readonly DateTimeOffset Start = UsageEnv.Utc(2026, 12, 22);

    private static TaskEvent Event(int id, string type, object payload) =>
        new(id, "job", id, type, Start.AddSeconds(id),
            JsonSerializer.SerializeToElement(payload, payload.GetType(), CapatazJson.Options), JobId: "job");

    private static TaskEvent Created(string? kind) => Event(1, JobEventTypes.JobCreated,
        new JobCreated("repo", "make it", "npm test", null, [], "HEAD", "abc", false, Kind: kind));

    private static TaskEvent Completed(int id) => Event(id, JobEventTypes.JobCompleted, new JobCompleted(false, [], []));

    [Fact]
    public void A_visual_review_that_could_not_verify_makes_the_job_unverified()
    {
        var state = JobProjection.Fold(
        [
            Created("motion"),
            Event(2, JobEventTypes.VisualStarted, new VisualStarted("gemini", null, "abc")),
            Event(3, JobEventTypes.VisualFinished, new VisualFinished(null, "no provider accepts images", Unverified: true)),
            Completed(4),
        ], Start);

        Assert.Equal("no provider accepts images", state.Visual?.Skipped);
        Assert.True(state.Unverified);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public void Without_a_test_command_only_an_approved_review_that_counts_verifies(bool approved, bool visualUnverified, bool expected)
    {
        var state = JobProjection.Fold(
        [
            Event(1, JobEventTypes.JobCreated, new JobCreated("repo", "make it", null, null, [], "HEAD", "abc", false, Kind: "motion")),
            Event(2, JobEventTypes.VisualFinished, new VisualFinished(new CriticReview(approved, "", [], "gemini", 1), Unverified: visualUnverified)),
            Completed(3),
        ], Start);

        Assert.Equal(expected, state.Unverified);
    }

    [Fact]
    public void A_code_job_with_a_test_command_is_still_verified()
    {
        var state = JobProjection.Fold([Created(null), Completed(2)], Start);

        Assert.Null(state.Visual);
        Assert.False(state.Unverified);
    }

    [Fact]
    public void A_visual_feedback_repair_has_its_own_trigger_and_title()
    {
        var request = new RepairRequest("job", null, RepairKind.VisualFeedback, "repo", "branch", "make it", "codex", "",
            [], [], [], null);

        var withoutDetails = RepairPrompt.Build(request, [], []);
        var withDetails = RepairPrompt.Build(request, [], ["blocking: the title is cut"]);

        Assert.Equal("visual_feedback", ModelPolicy.TriggerOf(RepairKind.VisualFeedback));
        Assert.Contains("## Visual review findings to fix", withoutDetails);
        Assert.DoesNotContain("no file changes", withoutDetails);
        Assert.Contains("## Visual review findings to fix", withDetails);
    }
}
