using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class JobPlanExecutorTests
{
    private static Subtask TaskOf(string id) => new(id, $"Implement {id}", $"Create the {id} file",
        [$"{id}.txt"], [], $"The {id} file exists", id == "A" ? "fake-a" : "fake-b");

    private static WorkerRegistry Registry() => new([
        new FakeWorker(new FakeWorkerOptions { Name = "fake-a", FileName = "A.txt" }),
        new FakeWorker(new FakeWorkerOptions { Name = "fake-b", FileName = "B.txt" }),
    ]);

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Edited_model_and_dependencies_survive_approval_and_execute_without_a_lead_call()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync(2,
            new FakeWorkerOptions { Name = "fake-a", FileName = "A.txt" },
            new FakeWorkerOptions { Name = "fake-b", FileName = "B.txt" });
        var lead = new FakeLead();
        var host = new JobRunnerHost(harness.CreateJobRunner(lead), NullLogger<JobRunnerHost>.Instance);
        var registry = Registry();
        var catalog = Build.WorkerCatalog(registry, Options.Create(harness.Options));
        var executor = new JobPlanExecutor(harness.Store, harness.Worktrees, catalog, host);
        var (jobId, _) = await harness.CreateJobAsync(repo, configure: job => job with { PlanOnly = true, AllowedWorkers = ["fake-a", "fake-b"] });
        var original = new Plan([TaskOf("A"), TaskOf("B")]);
        await harness.Store.AppendAsync(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, original, [], []), new EventScope(jobId, null));
        await harness.Store.AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(true, [], []), new EventScope(jobId, null));
        var edited = original with { Subtasks = [original.Subtasks[0] with { Model = "chosen", Effort = "high" },
            original.Subtasks[1] with { DependsOn = ["A"] }] };
        Assert.Equal(JobEditPlanStatus.Edited, (await executor.EditPlanAsync(jobId, edited)).Status);
        using var subscription = harness.Hub.Subscribe(jobId);
        using var timeout = new CancellationTokenSource(TestTimeouts.Flow);
        Assert.Equal(JobExecutePlanStatus.Started, (await executor.ExecutePlanAsync(jobId, null)).Status);
        await foreach (var frame in subscription.Reader.ReadAllAsync(timeout.Token))
        {
            if (!frame.Durable || !JobEventTypes.IsTerminal(frame.Type)) continue;
            Assert.Equal(JobEventTypes.JobCompleted, frame.Type);
            break;
        }
        await host.StopAsync(CancellationToken.None);
        var events = await harness.Store.ReadJobAsync(jobId);
        var saved = EffectivePlan.From(events)!;
        Assert.Equal("chosen", saved.Subtasks[0].Model);
        Assert.Equal(["A"], saved.Subtasks[1].DependsOn);
        Assert.Contains(events, item => item.Type == JobEventTypes.PlanApproved);
        Assert.Equal("chosen", events.First(item => item.Type == EventTypes.TaskCreated && item.SubtaskId == "A").GetPayload<TaskCreated>().Model);
        Assert.Equal(0, lead.Calls);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Editing_rejects_a_cycle_and_leaves_the_saved_plan_unchanged()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync();
        var host = new JobRunnerHost(harness.CreateJobRunner(new FakeLead()), NullLogger<JobRunnerHost>.Instance);
        var catalog = Build.WorkerCatalog(Registry(), Options.Create(harness.Options));
        var executor = new JobPlanExecutor(harness.Store, harness.Worktrees, catalog, host);
        var (jobId, _) = await harness.CreateJobAsync(repo, configure: job => job with { PlanOnly = true, AllowedWorkers = ["fake-a", "fake-b"] });
        var original = new Plan([TaskOf("A"), TaskOf("B")]);
        await harness.Store.AppendAsync(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, original, [], []), new EventScope(jobId, null));
        await harness.Store.AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(true, [], []), new EventScope(jobId, null));
        var cyclic = original with { Subtasks = [original.Subtasks[0] with { DependsOn = ["B"] }, original.Subtasks[1] with { DependsOn = ["A"] }] };
        var result = await executor.EditPlanAsync(jobId, cyclic);
        Assert.Equal(JobEditPlanStatus.InvalidPlan, result.Status);
        Assert.Contains("cycle", result.Detail!);
        var events = await harness.Store.ReadJobAsync(jobId);
        Assert.DoesNotContain(events, item => item.Type == JobEventTypes.PlanEdited);
        Assert.Empty(EffectivePlan.From(events)!.Subtasks[0].DependsOn);
    }
}
