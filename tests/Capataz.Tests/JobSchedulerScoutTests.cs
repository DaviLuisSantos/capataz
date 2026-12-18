using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class JobSchedulerScoutTests
{
    private static readonly ScoutHandoff Handoff = new(["src/A.cs", "src/B.cs"], "dotnet test", "Mexer em A.");

    [Fact]
    public async Task Handoff_of_the_scout_reaches_the_subtask_request()
    {
        var run = await RunAsync(scoutOn: true, scout: new FakeScout(Handoff));

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        Assert.Equal(1, run.Scout.Calls);
        var text = Assert.Single(run.Runner.Requests).Handoff;
        Assert.NotNull(text);
        Assert.Contains("src/A.cs", text);
        Assert.Contains("Mexer em A.", text);
    }

    [Fact]
    public async Task Handoff_is_cut_at_the_configured_size()
    {
        var run = await RunAsync(scoutOn: true, scout: new FakeScout(Handoff), configure: o => o.Scout.MaxHandoffChars = 60);

        var text = Assert.Single(run.Runner.Requests).Handoff;
        Assert.NotNull(text);
        Assert.True(text.Length <= 60, text);
    }

    [Fact]
    public async Task Job_without_the_scout_flag_does_not_run_the_scout()
    {
        var run = await RunAsync(scoutOn: false, scout: new FakeScout(Handoff));

        Assert.Equal(0, run.Scout.Calls);
        Assert.Null(Assert.Single(run.Runner.Requests).Handoff);
    }

    [Fact]
    public async Task Race_does_not_run_the_scout()
    {
        var run = await RunAsync(scoutOn: true, scout: new FakeScout(Handoff), race: 2, workers: ["a", "b"]);

        Assert.Equal(0, run.Scout.Calls);
        Assert.All(run.Runner.Requests, r => Assert.Null(r.Handoff));
    }

    [Fact]
    public async Task Question_does_not_run_the_scout()
    {
        var run = await RunAsync(scoutOn: true, scout: new FakeScout(Handoff), question: true);

        Assert.Equal(0, run.Scout.Calls);
        Assert.Null(Assert.Single(run.Runner.Requests).Handoff);
    }

    [Fact]
    public async Task Without_a_scout_service_the_subtask_runs_normally()
    {
        var run = await RunAsync(scoutOn: true, scout: null);

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        Assert.Null(Assert.Single(run.Runner.Requests).Handoff);
    }

    [Fact]
    public async Task Scout_that_gives_nothing_does_not_stop_the_subtask()
    {
        var run = await RunAsync(scoutOn: true, scout: new FakeScout(null));

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        Assert.Equal(1, run.Scout.Calls);
        Assert.Null(Assert.Single(run.Runner.Requests).Handoff);
    }

    [Fact]
    public async Task Scout_that_throws_does_not_stop_the_subtask()
    {
        var run = await RunAsync(scoutOn: true, scout: new FakeScout(null, throws: true));

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        Assert.Null(Assert.Single(run.Runner.Requests).Handoff);
    }

    [Fact]
    public async Task Each_subtask_gets_its_own_scout_call()
    {
        var run = await RunAsync(scoutOn: true, scout: new FakeScout(Handoff), subtasks: 2);

        Assert.Equal(2, run.Scout.Calls);
        Assert.All(run.Runner.Requests, r => Assert.NotNull(r.Handoff));
    }

    private sealed record Run(ScheduleResult Result, StubRunner Runner, FakeScout Scout);

    private static async Task<Run> RunAsync(
        bool scoutOn, FakeScout? scout, int? race = null, bool question = false, int subtasks = 1,
        string[]? workers = null, Action<CapatazOptions>? configure = null)
    {
        workers ??= ["a"];
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        configure?.Invoke(h.Options);
        var options = Microsoft.Extensions.Options.Options.Create(h.Options);
        var registry = new WorkerRegistry(workers.Select(w => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = w })));
        var catalog = Build.WorkerCatalog(registry, options);
        var runner = new StubRunner();
        var scheduler = Build.JobScheduler(runner, h.Store, h.Repair, h.Guard, h.Policy, catalog, options: options, scout: scout, paths: h.Paths);

        var plan = race is { } n
            ? new Plan(Enumerable.Range(1, n)
                .Select(i => new Subtask($"race-{i}", $"Race {i}", "Do it", [], [], "done", workers[i - 1]))
                .ToList())
            : new Plan(Enumerable.Range(1, subtasks)
                .Select(i => new Subtask($"s{i}", "Title", "Do it", [], [], "done", workers[0]))
                .ToList());
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Corrigir o bug", configure: j => j with
        {
            SkipPlan = true,
            AllowedWorkers = workers,
            Race = race,
            Question = question,
            Scout = scoutOn,
        });

        var result = await scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);
        return new Run(result, runner, scout ?? new FakeScout(null));
    }

    private sealed class FakeScout(ScoutHandoff? handoff, bool throws = false) : IScout
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<ScoutHandoff?> ScoutAsync(string jobId, JobCreated job, Subtask subtask, string? repoMap, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            if (throws)
                throw new InvalidOperationException("scout broke");
            return Task.FromResult(handoff);
        }
    }

    private sealed class StubRunner : ISubtaskRunner
    {
        private readonly List<SubtaskRunRequest> _requests = [];

        public IReadOnlyList<SubtaskRunRequest> Requests
        {
            get { lock (_requests) return [.. _requests]; }
        }

        public Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            lock (_requests)
                _requests.Add(request);
            return Task.FromResult(new SubtaskOutcome(request.Subtask.Id, "t", true, null, null));
        }
    }
}
