using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Stats;

namespace Capataz.Tests;

public class CheckFoldTests
{
    private static readonly DateTimeOffset Start = UsageEnv.Utc(2026, 12, 22);

    private static TaskEvent Event(int id, string type, object payload, int seconds = 0) =>
        new(id, "job", id, type, Start.AddSeconds(seconds),
            JsonSerializer.SerializeToElement(payload, payload.GetType(), CapatazJson.Options), JobId: "job");

    private static TaskEvent Created() => Event(1, JobEventTypes.JobCreated,
        new JobCreated("repo", "make a video", null, null, [], "HEAD", "abc", false, Kind: "motion"));

    private static CheckFinished Check(string stage, bool passed) => new(stage, passed, passed ? 0 : 1, false, 10, [], []);

    [Fact]
    public void The_last_check_of_each_stage_is_kept()
    {
        var state = JobProjection.Fold(
        [
            Created(),
            Event(2, JobEventTypes.CheckFinished, Check("lint", false)),
            Event(3, JobEventTypes.CheckFinished, Check("stills", true)),
            Event(4, JobEventTypes.CheckFinished, Check("lint", true)),
        ], Start);

        Assert.Equal(["stills", "lint"], state.Checks.Select(c => c.Stage));
        Assert.True(state.Checks[1].Passed);
    }

    [Theory]
    [InlineData("A narrated video about compost", false, true)]
    [InlineData("A narrated video about compost", true, false)]
    [InlineData("A silent video about compost", false, false)]
    public void A_voice_the_request_speaks_of_and_the_job_did_not_make_is_a_warning(string prompt, bool spoke, bool warns)
    {
        var state = JobProjection.Fold(
        [
            Event(1, JobEventTypes.JobCreated, new JobCreated("repo", prompt, null, null, [], "HEAD", "abc", false, Kind: "motion")),
            .. spoke ? [Event(2, JobEventTypes.ContractPrepared, new ContractPrepared(4, 1, "c1"))] : Array.Empty<TaskEvent>(),
            Event(3, JobEventTypes.JobCompleted, new JobCompleted(false, [], [], "branch", "c1")),
        ], Start);

        Assert.Equal(warns, state.VoiceNotMade);
        Assert.Equal(warns, Capataz.Cli.Reports.DeliveryWarnings(state).Any());
    }

    [Fact]
    public void The_check_phase_is_timed_between_its_two_events()
    {
        var report = JobTiming.Compute(
        [
            Created(),
            Event(2, JobEventTypes.CheckStarted, new CheckStarted("lint", "npx lint", "abc"), 1),
            Event(3, JobEventTypes.CheckFinished, Check("lint", true), 4),
        ]);

        Assert.Equal(new PhaseTiming("check", 3000, 1), Assert.Single(report.Phases, p => p.Phase == "check"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_check_findings_repair_never_says_nothing_changed(bool withOutput)
    {
        IReadOnlyList<string> output = withOutput ? ["[overlap] .title: text overlaps"] : [];
        var request = new RepairRequest("job", null, RepairKind.CheckFindings, "repo", "branch", "make a video", "fake", "",
            [], output, [], null);

        var prompt = RepairPrompt.Build(request, [], output);

        Assert.Contains("## Check findings to fix", prompt);
        Assert.DoesNotContain("produced no file changes", prompt);
    }

    [Theory]
    [InlineData("stuck_loop: repeated read", false)]
    [InlineData("max_steps: 50 steps", true)]
    [InlineData(null, true)]
    public void Only_a_repair_after_the_step_limit_speaks_of_partial_changes(string? reason, bool partial)
    {
        var request = new RepairRequest("job", "s1", RepairKind.SubtaskMaxSteps, "repo", "branch", "do it", "fake", "",
            [], [], [], null);

        var prompt = RepairPrompt.Build(request, [], [], failureReason: reason);

        Assert.Equal(partial, prompt.Contains("Any partial changes it made are already in this"));
        Assert.Equal(!partial, prompt.Contains("Inspect the current diff first. Preserve valid work."));
    }
}
