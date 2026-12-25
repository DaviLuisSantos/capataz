using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class JobStatePauseAndPrTests
{
    private const string J = "jobpause";
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static JobState Fold(params (string Type, object Payload)[] events)
    {
        var all = new List<(string Type, object Payload)>
        {
            (JobEventTypes.JobCreated, new JobCreated("C:/repo", "do it", "dotnet test", null, ["dsh"], "HEAD", "abc", false)),
        };
        all.AddRange(events);
        return JobProjection.Fold(
            all.Select((e, i) => new TaskEvent(i + 1, J, i + 1, e.Type, T0.AddSeconds(i),
                JsonSerializer.SerializeToElement(e.Payload, CapatazJson.Options), J, null)),
            T0.AddMinutes(1));
    }

    private static readonly (string, object) Pause = (JobEventTypes.JobPauseRequested, new JobPauseRequested("cli"));
    private static readonly (string, object) Cancel = (JobEventTypes.JobCancelled, new JobCancelled("stopped", []));

    [Fact]
    public void A_cancel_after_a_pause_request_is_paused_until_the_job_resumes()
    {
        Assert.True(Fold(Pause, Cancel).Paused);

        var resumed = (JobEventTypes.JobResumed, (object)new JobResumed([]));
        Assert.False(Fold(Pause, Cancel, resumed).Paused);
        Assert.False(Fold(Pause, Cancel, resumed, Cancel).Paused);
    }

    [Fact]
    public void A_plain_cancel_is_not_paused()
    {
        var state = Fold(Cancel);

        Assert.Equal(JobStatus.Cancelled, state.Status);
        Assert.False(state.Paused);
    }

    [Fact]
    public void The_last_pull_request_event_is_kept()
    {
        var state = Fold(
            (JobEventTypes.JobPullRequest, new JobPullRequest(7, "https://x/pull/7", "capataz/j", "c1", "opened", "cli")),
            (JobEventTypes.JobPullRequest, new JobPullRequest(7, "https://x/pull/7", "capataz/j", "c2", "updated", "auto")));

        Assert.Equal("c2", state.PullRequest?.Commit);
        Assert.Equal("updated", state.PullRequest?.Action);
    }
}
