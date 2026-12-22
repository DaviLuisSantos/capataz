using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>The critic runs alongside the integration verification, and is dropped when the verification rejects the commit.</summary>
public sealed class SpeculativeReviewTests : IDisposable
{
    private static readonly TimeSpan TestTimeout = TestTimeouts.Flow;

    private static readonly CriticReview Approval = new(true, "good", [], "codex", 1);

    private readonly TempDir _data = new("capataz-speculative");

    public void Dispose() => _data.Dispose();

    private string Marker => Path.Combine(_data.Path, "critic-called.txt");

    /// <summary>A test command that passes once <see cref="Marker"/> exists, and fails when it never shows up.</summary>
    private string PassesAfterTheMarker => OperatingSystem.IsWindows()
        ? $"(for /L %i in (1,1,60) do @if exist \"{Marker}\" (exit 0) else (ping -n 2 127.0.0.1 >nul)) & exit 1"
        : $"i=0; while [ $i -lt 60 ]; do [ -e \"{Marker}\" ] && exit 0; sleep 1; i=$((i+1)); done; exit 1";

    private static async Task<(JobState State, List<TaskEvent> Events)> RunAsync(CoreHarness h, IDiffCritic critic, string testCommand)
    {
        using var repo = await TempGitRepo.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { SkipPlan = true, Review = true, TestCommand = testCommand });

        await h.CreateJobRunner(new FakeLead(), critic: critic)
            .RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        return (JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow), await h.JobStreamEventsAsync(jobId));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_critic_starts_before_the_verification_ends()
    {
        await using var h = await CoreHarness.CreateAsync();
        var critic = new FakeCritic(async (_, ct) =>
        {
            await File.WriteAllTextAsync(Marker, "called", ct);
            return Approval;
        });

        var (state, events) = await RunAsync(h, critic, PassesAfterTheMarker);

        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.True(Assert.Single(events, e => e.Type == JobEventTypes.JobVerifyFinished).GetPayload<JobVerifyFinished>().Passed);
        // The review made during the verification is the job's: the critic is not asked again.
        Assert.Equal(1, critic.Calls);
        Assert.Null(Assert.Single(events, e => e.Type == JobEventTypes.CriticFinished).GetPayload<CriticFinished>().Skipped);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_failed_verification_discards_the_early_review()
    {
        await using var h = await CoreHarness.CreateAsync();
        // Answers only when it is cancelled.
        var critic = new FakeCritic((_, ct) => new TaskCompletionSource<CriticReview?>().Task.WaitAsync(ct));

        var (state, events) = await RunAsync(h, critic, "exit 1");

        Assert.Equal(JobStatus.Failed, state.Status);
        Assert.Equal(RepairKind.IntegrationTest, Assert.Single(h.Repair.Calls).Kind);
        Assert.NotNull(Assert.Single(events, e => e.Type == JobEventTypes.CriticFinished).GetPayload<CriticFinished>().Skipped);
        Assert.Equal(JobEventTypes.JobFailed, events[^1].Type);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task With_the_option_off_the_critic_waits_for_the_verification()
    {
        await using var h = await CoreHarness.CreateAsync();
        h.Options.SpeculativeReview = false;
        var critic = new FakeCritic((_, _) => Task.FromResult<CriticReview?>(Approval));

        var (state, events) = await RunAsync(h, critic, "exit 0");

        Assert.Equal(JobStatus.Completed, state.Status);
        var types = events.Select(e => e.Type).ToList();
        Assert.InRange(types.IndexOf(JobEventTypes.CriticStarted), types.IndexOf(JobEventTypes.JobVerifyFinished) + 1, types.Count);
    }

    private sealed class FakeCritic(Func<CriticRequest, CancellationToken, Task<CriticReview?>> answer) : IDiffCritic
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<CriticReview?> ReviewAsync(CriticRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return answer(request, ct);
        }
    }
}
