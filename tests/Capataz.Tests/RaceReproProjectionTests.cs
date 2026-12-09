using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class RaceReproProjectionTests
{
    private const string J = "job-race";
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static long _id;

    private static TaskEvent E(string type, object payload, int sec, string? subtaskId = null) =>
        new(++_id, J, (int)_id, type, T0.AddSeconds(sec),
            JsonSerializer.SerializeToElement(payload, CapatazJson.Options), J, subtaskId);

    private static TaskEvent Created(int? race = null, int? promptTokens = null, bool reproTest = false) =>
        E(JobEventTypes.JobCreated,
            new JobCreated("C:/repo", "fix it", "dotnet test", null, ["dsh", "codex"], "HEAD", "abc", false,
                Race: race, PromptTokens: promptTokens, ReproTest: reproTest), 0);

    private static Plan TwoRacers() => new([
        new Subtask("race-1", "R1", "desc", [], [], "ok", "dsh"),
        new Subtask("race-2", "R2", "desc", [], [], "ok", "codex"),
    ]);

    private static TaskEvent PlanCreated() =>
        E(JobEventTypes.PlanCreated, new PlanCreated(1, TwoRacers(), [], []), 1);

    private static RaceFinished Finished(string? winner) => new(winner, "reason",
        [new RaceEntry("race-1", "dsh", "b1", RaceStatuses.Passed, null),
         new RaceEntry("race-2", "codex", "b2", RaceStatuses.Passed, null)], []);

    [Fact]
    public void Created_fields_are_projected()
    {
        var s = JobProjection.Fold([Created(race: 3, promptTokens: 1234, reproTest: true)], T0);

        Assert.Equal(1234, s.PromptTokens);
        Assert.True(s.ReproTest);
        Assert.Equal(3, s.RaceSize);
        Assert.Null(s.Race);
        Assert.Null(s.Repro);
    }

    [Fact]
    public void Race_started_sets_size_and_finished_sets_result()
    {
        var finished = Finished("race-2");
        var s = JobProjection.Fold([
            Created(race: 3),
            PlanCreated(),
            E(JobEventTypes.RaceStarted, new RaceStarted([
                new RaceContestant("race-1", "dsh", "a"), new RaceContestant("race-2", "codex", "b")]), 2),
            E(JobEventTypes.RaceFinished, finished, 9),
        ], T0.AddMinutes(1));

        Assert.Equal(2, s.RaceSize);
        Assert.Equal("race-2", s.Race!.Winner);
        Assert.Equal(2, s.Race.Entries.Count);
    }

    [Fact]
    public void Repro_event_is_projected()
    {
        var s = JobProjection.Fold([
            Created(reproTest: true),
            E(JobEventTypes.JobRepro, new ReproChecked(ReproOutcomes.Reproduced, ["t.cs"], "abc123", ["fail"], "ok"), 3),
        ], T0.AddMinutes(1));

        Assert.Equal(ReproOutcomes.Reproduced, s.Repro!.Outcome);
        Assert.Equal(["t.cs"], s.Repro.TestFiles);
    }

    [Fact]
    public void Winner_decides_no_changes_and_partial()
    {
        var s = JobProjection.Fold([
            Created(race: 2),
            PlanCreated(),
            E(EventTypes.TaskCompleted, new TaskCompleted(true, NoChanges: true, Partial: "left over"), 5, "race-1"),
            E(EventTypes.TaskCompleted, new TaskCompleted(true, NoChanges: false), 6, "race-2"),
            E(JobEventTypes.RaceFinished, Finished("race-2"), 7),
            E(JobEventTypes.JobCompleted, new JobCompleted(false, ["race-2"], []), 8),
        ], T0.AddMinutes(1));

        Assert.False(s.NoChanges);
        Assert.Null(s.Partial);
    }

    [Fact]
    public void Winner_without_changes_marks_no_changes_and_its_partial_only()
    {
        var s = JobProjection.Fold([
            Created(race: 2),
            PlanCreated(),
            E(EventTypes.TaskCompleted, new TaskCompleted(true, NoChanges: true, Partial: "only me"), 5, "race-1"),
            E(EventTypes.TaskCompleted, new TaskCompleted(true, NoChanges: false, Partial: "other"), 6, "race-2"),
            E(JobEventTypes.RaceFinished, Finished("race-1"), 7),
            E(JobEventTypes.JobCompleted, new JobCompleted(false, ["race-1"], []), 8),
        ], T0.AddMinutes(1));

        Assert.True(s.NoChanges);
        Assert.Equal("only me", s.Partial);
    }

    [Fact]
    public void Without_winner_all_subtasks_count()
    {
        var s = JobProjection.Fold([
            Created(race: 2),
            PlanCreated(),
            E(EventTypes.TaskCompleted, new TaskCompleted(true, NoChanges: true), 5, "race-1"),
            E(EventTypes.TaskCompleted, new TaskCompleted(true, NoChanges: true), 6, "race-2"),
            E(JobEventTypes.RaceFinished, Finished(null), 7),
            E(JobEventTypes.JobCompleted, new JobCompleted(false, ["race-1", "race-2"], []), 8),
        ], T0.AddMinutes(1));

        Assert.True(s.NoChanges);
    }
}
