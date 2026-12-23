using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class CriticalPathTests
{
    private static Subtask S(string id, params string[] dependsOn) =>
        new(id, $"Title {id}", $"Do {id}", [$"{id}.txt"], dependsOn, "done", "fake");

    [Fact]
    public void The_longest_chain_goes_first_and_the_rest_keep_the_plan_order()
    {
        var plan = new Plan([S("D"), S("E"), S("A"), S("B", "A"), S("C", "B")]);

        Assert.Equal(["A", "B", "D", "E", "C"], JobScheduler.PriorityOrder(plan));
    }

    [Fact]
    public void With_the_same_depth_the_subtask_with_more_dependents_goes_first()
    {
        var plan = new Plan([S("Y"), S("X"), S("V", "Y"), S("Z", "X"), S("W", "X")]);

        Assert.Equal(["X", "Y", "V", "Z", "W"], JobScheduler.PriorityOrder(plan));
    }

    [Fact]
    public void A_plan_without_dependencies_keeps_its_order()
    {
        var plan = new Plan([S("A"), S("B"), S("C")]);

        Assert.Equal(["A", "B", "C"], JobScheduler.PriorityOrder(plan));
    }

    [Fact]
    public async Task Ready_subtasks_start_along_the_critical_path()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo);
        var runner = new RecordingRunner(roots: 3);
        var scheduler = Build.JobScheduler(runner, h.Store, h.Repair, policy: new SlowForTheFirst(first: "A", last: "E"), paths: h.Paths);
        var plan = new Plan([S("D"), S("E"), S("A"), S("B", "A"), S("C", "B")]);

        var result = await scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.True(result.Succeeded, result.FailureReason);
        // A starts before D and E although the plan lists it last; B and C follow their dependencies.
        Assert.Equal(["A", "D", "E"], runner.Started.Take(3));
        Assert.Equal(["A", "B", "C", "D", "E"], result.Completed.Order());
    }

    /// <summary>
    /// Answers the first subtask only after the last one asked: what is prepared before a run takes longer for one subtask than
    /// for another, and must not change who goes first.
    /// </summary>
    private sealed class SlowForTheFirst(string first, string last) : IModelPolicy
    {
        private readonly TaskCompletionSource _lastAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<PolicyChoice> ChooseAsync(PolicyRequest request, CancellationToken ct)
        {
            if (request.SubtaskId == last)
                _lastAsked.TrySetResult();
            if (request.SubtaskId == first)
                await _lastAsked.Task.WaitAsync(ct);
            return new PolicyChoice(true, new RouteResolution(
                request.Role.ToString().ToLowerInvariant(), request.PlannedWorker, request.PlannedModel, request.PlannedEffort,
                request.PlannedWorker, request.PlannedModel, request.PlannedEffort, request.PlannedReason));
        }
    }

    /// <summary>No run ends before all the <paramref name="roots"/> started, so what they unblock cannot come among them.</summary>
    private sealed class RecordingRunner(int roots) : ISubtaskRunner
    {
        private readonly TaskCompletionSource _rootsStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> _started = [];

        public IReadOnlyList<string> Started
        {
            get { lock (_started) return [.. _started]; }
        }

        public async Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            lock (_started)
            {
                _started.Add(request.Subtask.Id);
                if (_started.Count == roots)
                    _rootsStarted.TrySetResult();
            }
            await _rootsStarted.Task.WaitAsync(ct);
            return new SubtaskOutcome(request.Subtask.Id, "", true, null, "commit");
        }
    }
}
