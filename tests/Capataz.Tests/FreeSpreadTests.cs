using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Routing;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>The subtasks of a split job, all planned for the same free worker, shared with the other free one.</summary>
public class FreeSpreadTests
{
    [Fact]
    public async Task Subtasks_of_a_split_job_are_shared_between_the_free_workers()
    {
        var calls = await RunAsync(swarm: true, able: ["gemini", "opencode"]);

        Assert.Equal(["gemini", "gemini", "opencode", "opencode"], calls.Select(c => c.Worker).Order());
        Assert.All(calls.Where(c => c.Worker == "opencode"), c => Assert.Equal(RouteReasons.Spread, c.Reason));
    }

    [Theory]
    // The plan runs as it was written.
    [InlineData(false, true, false)]
    // The selector left the other one out: no quota, or an open circuit.
    [InlineData(true, false, false)]
    // The caller wrote the plan.
    [InlineData(true, true, true)]
    public async Task Subtasks_stay_on_the_worker_of_the_plan(bool swarm, bool otherAble, bool callerPlan)
    {
        var calls = await RunAsync(swarm, otherAble ? ["gemini", "opencode"] : ["gemini"], callerPlan);

        Assert.All(calls, c => Assert.Equal("gemini", c.Worker));
    }

    private static async Task<List<(string Worker, string Reason)>> RunAsync(bool swarm, string[] able, bool callerPlan = false)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        string[] workers = ["gemini", "opencode", "codex"];
        h.Options.Workers["gemini"] = new() { Billing = "Free" };
        h.Options.Workers["opencode"] = new() { Billing = "Free" };
        var options = Microsoft.Extensions.Options.Options.Create(h.Options);
        var catalog = Build.WorkerCatalog(
            new WorkerRegistry(workers.Select(w => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = w }))), options);
        var plan = new Plan([.. Enumerable.Range(1, 4).Select(i => new Subtask($"T{i}", $"Title {i}", "Do it", [$"{i}.txt"], [], "done", "gemini"))]);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with
        {
            AllowedWorkers = workers,
        });
        var runner = new HoldingRunner(plan.Subtasks.Count);
        var result = await Build.JobScheduler(runner, h.Store, h.Repair, catalog: catalog, options: options, paths: h.Paths, selector: new Selector(catalog, able))
            .RunAsync(jobId, plan, job, 60, CancellationToken.None,
                swarm: swarm ? new SwarmRun(plan, null, (_, _) => Task.FromResult(new AmendmentDraft(null)), workers, ShareWorkers: !callerPlan) : null)
            .WaitAsync(TestTimeouts.Flow);

        Assert.True(result.Succeeded, result.FailureReason);
        return runner.Calls;
    }

    private sealed class Selector(IWorkerCatalog catalog, string[] able) : IRouteSelector
    {
        public Task<RouteSelectionResult> SelectAsync(RouteSelectionRequest request, CancellationToken ct)
        {
            Assert.DoesNotContain("codex", request.Candidates);
            var ranked = able.Select(w => new RouteScoreBreakdown(
                new RouteCandidate(w, null, null, catalog.Get(w), null), 1, 1, 1, 1, 0, 0, 0, 1, 1)).ToList();
            return Task.FromResult(new RouteSelectionResult(true, ranked[0].Candidate, "ok", ranked, []));
        }
    }

    /// <summary>Ends no subtask before all of them run: what is shared is the work of the same moment.</summary>
    private sealed class HoldingRunner(int count) : ISubtaskRunner
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<(string Worker, string Reason)> Calls { get; } = [];

        public async Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            lock (Calls)
            {
                Calls.Add((request.Subtask.Worker, request.Route!.Reason));
                if (Calls.Count == count)
                    _all.SetResult();
            }
            await _all.Task.WaitAsync(ct);
            return new SubtaskOutcome(request.Subtask.Id, "t", true, null, null);
        }
    }
}
