using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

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
        var scheduler = Build.JobScheduler(runner, h.Store, h.Repair, policy: new Answering(new LateAnswers(3)), options: WithoutPacket, paths: h.Paths);
        var plan = new Plan([S("D"), S("E"), S("A"), S("B", "A"), S("C", "B")]);

        var result = await Task.Run(() => scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None)).WaitAsync(TestTimeouts.Flow);

        Assert.True(result.Succeeded, result.FailureReason);
        // A starts before D and E although the plan lists it last; B and C follow their dependencies.
        Assert.Equal(["A", "D", "E"], runner.Started.Take(3));
        Assert.Equal(["A", "B", "C", "D", "E"], result.Completed.Order());
    }

    /// <summary>
    /// The queue serves in order of arrival, and in a kind with stages of its own each subtask reads them from git before it is queued.
    /// </summary>
    [Fact]
    public async Task Ready_subtasks_are_queued_along_the_critical_path_whatever_their_stages_take()
    {
        using var repo = new TempDir("capataz-order");
        await using var h = await CoreHarness.CreateAsync();
        var jobId = Guid.CreateVersion7().ToString("N");
        var job = new JobCreated(repo.Path, "Write it", null, null, ["fake"], "HEAD", "abc", false, Kind: JobKinds.Document);
        await h.Store.AppendAsync(jobId, JobEventTypes.JobCreated, job, new EventScope(jobId, null));
        var pipeline = new CheckPipeline(new KindRegistry(), new LateStages(new LateAnswers(3)), new CheckPipelineTests.FakeRunner((_, _) => CheckPipelineTests.Exit(0)),
            Build.ArtifactCollector(h.Paths, h.Store), h.Store,
            Build.FactualAudit(h.Store, h.Paths, new CheckPipelineTests.FakeRunner((_, _) => CheckPipelineTests.Exit(0))),
            Build.BrowserCheckStep(h.Store, h.Paths, new CheckPipelineTests.FakeRunner((_, _) => CheckPipelineTests.Exit(0)), WithoutPacket),
            WithoutPacket);
        // Nothing takes from this queue but the test.
        var queue = new TaskQueue();
        var scheduler = Build.JobScheduler(new QueuedSubtaskRunner(h.Store, queue, h.Tasks, h.Hub, pipeline, null), h.Store, h.Repair,
            policy: new Answering(new LateAnswers(0)), options: WithoutPacket, paths: h.Paths);
        using var stop = new CancellationTokenSource();
        var plan = new Plan([S("D"), S("E"), S("A"), S("B", "A"), S("C", "B")]);

        var run = Task.Run(() => scheduler.RunAsync(jobId, plan, job, 60, stop.Token));
        var queued = new List<string>();
        using (var limit = new CancellationTokenSource(TestTimeouts.Flow))
        {
            await foreach (var taskId in queue.ReadAllAsync(limit.Token))
            {
                queued.Add(taskId);
                if (queued.Count == 3)
                    break;
            }
        }
        await stop.CancelAsync();
        await run.WaitAsync(TestTimeouts.Flow);

        var subtaskOf = (await h.Store.ReadJobAsync(jobId)).Where(e => e.Type == JobEventTypes.SubtaskScheduled)
            .Select(e => e.GetPayload<SubtaskScheduled>()).ToDictionary(s => s.TaskId, s => s.SubtaskId);
        Assert.Equal(["A", "D", "E"], queued.Select(id => subtaskOf[id]));
    }

    [Fact]
    public async Task A_subtask_that_gives_up_its_turn_does_not_let_the_next_one_pass_those_before()
    {
        var first = new StartTurn(null);
        var second = new StartTurn(first.Given);
        var scouting = new StartTurn(first.Given);

        second.Give();
        scouting.Release();
        Assert.False(second.Given.IsCompleted);
        Assert.True(scouting.Given.IsCompleted);

        first.Give();
        await second.Given.WaitAsync(TestTimeouts.Flow);
    }

    // The packet of a subtask is read by git: without it a test alone says how long each one takes to prepare.
    private static readonly IOptions<CapatazOptions> WithoutPacket = Options.Create(
        new CapatazOptions { ContextPacket = new ContextPacketOptions { Enabled = false } });

    /// <summary>
    /// Holds what is asked until <paramref name="count"/> asked, then answers the others from the second on, the first after them, and
    /// at once from there on. Each one goes on inside <c>SetResult</c>, as far as it can, before the next is let go: the order does
    /// not depend on time.
    /// </summary>
    private sealed class LateAnswers(int count)
    {
        private readonly List<TaskCompletionSource> _held = [];
        private bool _open;

        public Task AskAsync()
        {
            List<TaskCompletionSource> held;
            lock (_held)
            {
                if (!_open && _held.Count < count - 1)
                {
                    var answer = new TaskCompletionSource();
                    _held.Add(answer);
                    return answer.Task;
                }
                _open = true;
                held = [.. _held];
                _held.Clear();
            }
            foreach (var answer in held.Skip(1).Concat(held.Take(1)))
                answer.SetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class LateStages(LateAnswers answers) : IStageSource
    {
        public async Task<IReadOnlyList<CheckStage>> StagesAsync(KindDefinition kind, RepoConfig? repo,
            Func<string, CancellationToken, Task<string?>> readFile, CancellationToken ct,
            Func<CancellationToken, Task<IReadOnlyList<string>>>? listFiles = null)
        {
            await answers.AskAsync().ConfigureAwait(false);
            return [new CheckStage("lint", "lint", "subtask")];
        }
    }

    private sealed class Answering(LateAnswers answers) : IModelPolicy
    {
        public async Task<PolicyChoice> ChooseAsync(PolicyRequest request, CancellationToken ct)
        {
            await answers.AskAsync().ConfigureAwait(false);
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
