using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capataz.Tests.Support;

/// <summary>Records repair requests and answers them with <see cref="Handler"/> (default: failure with needs_human).</summary>
public sealed class FakeRepairEngine : IRepairEngine
{
    private readonly List<RepairRequest> _calls = [];

    public Func<RepairRequest, RepairOutcome>? Handler { get; set; }

    public IReadOnlyList<RepairRequest> Calls
    {
        get { lock (_calls) return [.. _calls]; }
    }

    public static RepairOutcome Failure() =>
        new(false, null, 2, 0, [], null, 0m, 0m, "needs_human");

    public static RepairOutcome Success(string commit) =>
        new(true, commit, 1, 0, [], null, 0m, 0m, null);

    public Task<RepairOutcome> RepairAsync(RepairRequest request, ILogger? log, CancellationToken ct)
    {
        lock (_calls)
            _calls.Add(request);
        return Task.FromResult(Handler?.Invoke(request) ?? Failure());
    }
}

/// <summary>
/// The server's core pieces wired by hand (no HTTP): SQLite store in a temp dir, hub, queue, a task runner with
/// <c>maxConcurrency</c> loops, the orchestrator, fake workers, and the job scheduler on top.
/// </summary>
public sealed class CoreHarness : IAsyncDisposable
{
    private readonly TempDir _data = new("capataz-core");
    private readonly ServiceProvider _services;
    private readonly WorkerRegistry _registry;
    private readonly CancellationTokenSource _stop = new();
    private Task _runnerTask = Task.CompletedTask;

    private CoreHarness(IEnumerable<FakeWorkerOptions> workerOptions, int maxConcurrency, IEnumerable<IWorker>? customWorkers = null)
    {
        Paths = new DataPaths(_data.Path);
        TestDb.Seed(Paths.DatabasePath);
        var services = new ServiceCollection();
        services.AddDbContextFactory<CapatazDbContext>(o => o.UseSqlite($"Data Source={Paths.DatabasePath}"));
        _services = services.BuildServiceProvider();

        var time = TimeProvider.System;
        Hub = new TaskEventHub();
        Store = new SqliteEventStore(_services.GetRequiredService<IDbContextFactory<CapatazDbContext>>(), Hub, time);
        var git = new GitClient();
        Worktrees = new WorktreeManager(git, Build.Reaper());
        var registry = _registry = new WorkerRegistry(workerOptions.Select(o => (IWorker)new FakeWorker(o)).Concat(customWorkers ?? []));
        Queue = new TaskQueue();
        Options = new CapatazOptions();
        Options.Critic.Enabled = false; // the product default is on; tests turn it on where they need it
        QuestionWorktrees = Build.SharedWorktreePool(git, Worktrees, Paths, Microsoft.Extensions.Options.Options.Create(Options));
        var orchestrator = Build.TaskOrchestrator(
            Store, Hub, registry, Worktrees, new Verifier(Worktrees), Paths, time, NullLogger<TaskOrchestrator>.Instance,
            new DependencySync(TestDependencySync.Options, Worktrees), QuestionWorktrees);
        Guard = Build.BudgetGuard(Store, Microsoft.Extensions.Options.Options.Create(Options), time);
        Tasks = Build.TaskService(Store, Queue, registry, Worktrees, Guard);
        Runner = Build.TaskRunner(Queue, orchestrator, maxConcurrency, NullLogger<TaskRunner>.Instance);
        Repair = new FakeRepairEngine();
        Policy = Build.ModelPolicy(Store, Microsoft.Extensions.Options.Options.Create(Options), Guard);
        var catalog = Build.WorkerCatalog(_registry, Microsoft.Extensions.Options.Options.Create(Options), null, Guard);
        Scheduler = Build.JobScheduler(new QueuedSubtaskRunner(Store, Queue, Tasks, Hub), Store, Repair, Guard, Policy, catalog,
            worktrees: Worktrees, options: Microsoft.Extensions.Options.Options.Create(Options), paths: Paths);
        Initializer = new CapatazInitializer(
            _services.GetRequiredService<IDbContextFactory<CapatazDbContext>>(), Store, Queue, Worktrees, Paths, time, NullLogger<CapatazInitializer>.Instance);
    }

    public DataPaths Paths { get; }
    /// <summary>The harness's database, for the stores a test builds on it (memory, search, episodes).</summary>
    public IDbContextFactory<CapatazDbContext> Db => _services.GetRequiredService<IDbContextFactory<CapatazDbContext>>();
    /// <summary>The options the budget guard reads on every call: no limits by default; mutate <c>Options.Budget</c> to set them.</summary>
    public CapatazOptions Options { get; }
    public IBudgetGuard Guard { get; }
    /// <summary>The model policy shared by the scheduler and the job runners, on <see cref="Options"/> and <see cref="Guard"/>.</summary>
    public IModelPolicy Policy { get; }
    public TaskEventHub Hub { get; }
    public IEventStore Store { get; }
    public WorktreeManager Worktrees { get; }
    /// <summary>The orchestrator's pool, on by default as in production (see <c>Options.ReuseQuestionWorktree</c>).</summary>
    public SharedWorktreePool QuestionWorktrees { get; }
    public TaskQueue Queue { get; }
    public TaskService Tasks { get; }
    public TaskRunner Runner { get; }
    public JobScheduler Scheduler { get; }
    /// <summary>The scheduler's repair engine; fails with needs_human unless <see cref="FakeRepairEngine.Handler"/> is set.</summary>
    public FakeRepairEngine Repair { get; }
    public CapatazInitializer Initializer { get; }

    /// <summary>Workers available by default: fake, fake-noop, fake-slow (never finishes on its own).</summary>
    public static IEnumerable<FakeWorkerOptions> DefaultWorkers() =>
    [
        new FakeWorkerOptions(),
        new FakeWorkerOptions { Name = "fake-noop", MakeChanges = false },
        new FakeWorkerOptions { Name = "fake-slow", FileName = "slow.txt", Delay = TimeSpan.FromMinutes(5) },
    ];

    /// <summary>Three workers for a race: fake-a, fake-b and fake-c write a.txt, b.txt and c.txt.</summary>
    public static FakeWorkerOptions[] RaceWorkers() =>
    [
        new FakeWorkerOptions { Name = "fake-a", FileName = "a.txt" },
        new FakeWorkerOptions { Name = "fake-b", FileName = "b.txt" },
        new FakeWorkerOptions { Name = "fake-c", FileName = "c.txt" },
    ];

    /// <summary>Gives each worker its own model family, <c>family-&lt;name&gt;</c>, in <see cref="Options"/>.</summary>
    public void SetModelFamilies(params string[] workers)
    {
        foreach (var worker in workers)
            Options.Workers[worker] = new WorkerEntryOptions { ModelFamily = $"family-{worker}" };
    }

    public static Task<CoreHarness> CreateAsync(int maxConcurrency = 2, params FakeWorkerOptions[] extraWorkers) =>
        CreateAsync(maxConcurrency, [], extraWorkers);

    public static async Task<CoreHarness> CreateAsync(int maxConcurrency, IEnumerable<IWorker> customWorkers, params FakeWorkerOptions[] extraWorkers)
    {
        var harness = new CoreHarness([.. DefaultWorkers(), .. extraWorkers], maxConcurrency, customWorkers);
        await harness.Initializer.InitializeAsync();
        harness._runnerTask = Task.Run(() => harness.Runner.RunAsync(harness._stop.Token));
        return harness;
    }

    /// <summary>Writes the job's first event, which establishes the job stream and its scope.</summary>
    public async Task<(string JobId, JobCreated Job)> CreateJobAsync(
        TempGitRepo repo, string? buildCommand = null, string prompt = "Build the thing", Func<JobCreated, JobCreated>? configure = null)
    {
        var jobId = Guid.CreateVersion7().ToString("N");
        var job = new JobCreated(repo.Path, prompt, null, buildCommand, ["fake"], "HEAD", repo.InitialCommit, false);
        if (configure is not null)
            job = configure(job);
        await Store.AppendAsync(jobId, JobEventTypes.JobCreated, job, new EventScope(jobId, null));
        return (jobId, job);
    }

    /// <summary>
    /// A job runner on the harness's store, scheduler, repair engine and budget guard (it reads <see cref="Options"/>);
    /// the reserve lead and the escalator are optional.
    /// </summary>
    public JobRunner CreateJobRunner(
        ILead lead, ILead? fallbackLead = null, IJobEscalator? escalator = null, IRouteSignals? signals = null,
        IssueReader? issueReader = null, IDiffCritic? critic = null)
    {
        var options = Microsoft.Extensions.Options.Options.Create(Options);
        return Build.JobRunner(
            lead, Scheduler, Store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(Worktrees, Paths, Store),
            new JobVerifier(new Verifier(Worktrees), Worktrees, Store, options, Paths),
            Repair, Worktrees, Paths, Guard, fallbackLead, escalator, signals,
            Build.WorkerCatalog(_registry, options, signals, Guard), Policy, issueReader: issueReader, critic: critic);
    }

    /// <summary>Events of the subtask's task stream (task.created onwards), in global order.</summary>
    public async Task<List<TaskEvent>> SubtaskEventsAsync(string jobId, string subtaskId) =>
        (await Store.ReadJobAsync(jobId)).Where(e => e.SubtaskId == subtaskId && e.TaskId != jobId).ToList();

    public async Task<List<TaskEvent>> JobStreamEventsAsync(string jobId) =>
        (await Store.ReadJobAsync(jobId)).Where(e => e.TaskId == jobId).ToList();

    public async Task<bool> WaitUntilAsync(Func<Task<bool>> condition, int timeoutSeconds = TestTimeouts.FlowSeconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
                return true;
            await Task.Delay(10);
        }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await _runnerTask.WaitAsync(TestTimeouts.Flow);
        }
        catch (Exception)
        {
            // Shutting down; nothing useful to report.
        }
        await _services.DisposeAsync();
        SqliteConnection.ClearAllPools();
        _stop.Dispose();
        _data.Dispose();
    }
}
