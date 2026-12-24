using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Stats;

namespace Capataz.Tests;

public class SwarmStatsEmptyTests
{
    private static Subtask S(string id, params string[] dependsOn) =>
        new(id, $"Title {id}", $"Do {id}", [$"{id}.txt"], dependsOn, "done", "fake");

    private static Plan P(params Subtask[] subtasks) => new(subtasks);

    private static TaskEvent E<T>(string type, T payload, string task = "job", string? subtask = null)
    {
        var id = 0;
        return new(
            ++id,
            task,
            id,
            type,
            DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(payload, CapatazJson.Options),
            "job",
            subtask);
    }

    [Fact]
    public void Compute_returns_null_when_given_no_jobs()
    {
        Assert.Null(SwarmStats.Compute([], DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Compute_returns_null_when_the_only_job_has_a_single_subtask()
    {
        var jobEvents = new List<TaskEvent>
        {
            E(JobEventTypes.JobCreated, new JobCreated("repo", "prompt", null, null, ["fake"], "main", "abc", false)),
            E(JobEventTypes.PlanCreated, new PlanCreated(1, P(new[] { S("single") }), [], [])),
            E(JobEventTypes.JobCompleted, new JobCompleted(false, [], []))
        };

        // The plan has only one subtask, so it is not split into more than one.
        Assert.Null(SwarmStats.Compute([jobEvents], DateTimeOffset.UtcNow));
    }
}
