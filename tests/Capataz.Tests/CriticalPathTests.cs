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
        var runner = new RecordingRunner();
        var scheduler = Build.JobScheduler(runner, h.Store, h.Repair, policy: new PassThroughPolicy(), paths: h.Paths);
        var plan = new Plan([S("D"), S("E"), S("A"), S("B", "A"), S("C", "B")]);

        var result = await scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.True(result.Succeeded, result.FailureReason);
        // A starts before D and E although the plan lists it last; B and C follow their dependencies.
        Assert.Equal(["A", "D", "E"], runner.Started.Take(3));
        Assert.Equal(["A", "B", "C", "D", "E"], result.Completed.Order());
    }

    /// <summary>Answers at once, so the start order is the order the scheduler asked in.</summary>
    private sealed class PassThroughPolicy : IModelPolicy
    {
        public Task<PolicyChoice> ChooseAsync(PolicyRequest request, CancellationToken ct) =>
            Task.FromResult(new PolicyChoice(true, new RouteResolution(
                request.Role.ToString().ToLowerInvariant(), request.PlannedWorker, request.PlannedModel, request.PlannedEffort,
                request.PlannedWorker, request.PlannedModel, request.PlannedEffort, request.PlannedReason)));
    }

    private sealed class RecordingRunner : ISubtaskRunner
    {
        private readonly List<string> _started = [];

        public IReadOnlyList<string> Started
        {
            get { lock (_started) return [.. _started]; }
        }

        public Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            lock (_started)
                _started.Add(request.Subtask.Id);
            return Task.FromResult(new SubtaskOutcome(request.Subtask.Id, "", true, null, "commit"));
        }
    }
}
