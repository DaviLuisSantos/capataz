using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class ResourceReservationsTests
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = UsageEnv.Utc(2026, 12, 31);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Who_hangs_loses_the_resource_at_the_end_of_its_time_and_cannot_take_it_from_the_next_one()
    {
        var clock = new Clock();
        var reservations = new ResourceReservations(clock);
        var hung = reservations.TryTake("repo", ["db", "device"], Hour)!;
        Assert.Null(reservations.TryTake("repo", ["db"], Hour));
        Assert.NotNull(reservations.TryTake("other", ["db"], Hour));
        clock.Now += Hour / 2;
        Assert.True(reservations.Renew(hung, Hour));
        clock.Now += Hour / 2;
        Assert.Null(reservations.TryTake("repo", ["db"], Hour));

        clock.Now += Hour;
        Assert.NotNull(reservations.TryTake("repo", ["db"], Hour));

        Assert.False(reservations.Renew(hung, Hour));
        reservations.Release(hung);
        Assert.Null(reservations.TryTake("repo", ["db"], Hour));
        Assert.NotNull(reservations.TryTake("repo", ["device"], Hour));
    }

    /// <summary>The subtask waits for another job that has the resource, and gives it back although its worker fell.</summary>
    [Fact]
    public async Task A_worker_that_falls_gives_the_resource_back()
    {
        using var repo = await TempGitRepo.CreateAsync();
        File.WriteAllText(Path.Combine(repo.Path, ".capataz.json"), """{"exclusiveResources":{"staging":["e2e/**"]}}""");
        await using var h = await CoreHarness.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo);
        var plan = new Plan([new Subtask("A", "A", "A", ["e2e/login.spec.ts"], [], "done", "fake")]);
        var reservations = new ResourceReservations(TimeProvider.System);
        var other = reservations.TryTake(repo.Path, ["staging"], Hour)!;
        var runner = new FallingRunner(() => Assert.Null(reservations.TryTake(repo.Path, ["staging"], Hour)));

        var run = Build.JobScheduler(runner, h.Store, h.Repair, paths: h.Paths, resources: reservations)
            .RunAsync(jobId, plan, job, 60, CancellationToken.None);
        using (var limit = new CancellationTokenSource(TestTimeouts.Flow))
            while (!(await h.Store.ReadJobAsync(jobId, 0, limit.Token)).Any(e =>
                e.Type == JobEventTypes.SwarmNotice && e.GetPayload<SwarmNotice>() is { Kind: SwarmNotices.ResourceBusy, Files: ["staging"] }))
                await Task.Delay(10, limit.Token);
        Assert.Equal(0, runner.Runs);
        reservations.Release(other);

        Assert.False((await run.WaitAsync(TestTimeouts.Flow)).Succeeded);
        Assert.Equal(1, runner.Runs);
        Assert.NotNull(reservations.TryTake(repo.Path, ["staging"], Hour));
    }

    private sealed class FallingRunner(Action check) : ISubtaskRunner
    {
        public int Runs { get; private set; }

        public Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            Runs++;
            check();
            throw new IOException("the worker process died");
        }
    }
}
