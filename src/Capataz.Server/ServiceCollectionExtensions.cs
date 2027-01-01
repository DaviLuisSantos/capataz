using Capataz.Core;
using Capataz.Core.Approvals;
using Capataz.Core.Artifacts;
using Capataz.Core.Budget;
using Capataz.Core.Config;
using Capataz.Core.Stats;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Memory;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Projects;
using Capataz.Core.Routing;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

public static partial class ServiceCollectionExtensions
{
    /// <summary>Key of the worker used for repair escalation (Claude); tests replace it with a fake.</summary>
    public const string EscalationWorkerKey = "capataz-escalation";

    public static IServiceCollection AddCapataz(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<CapatazOptions>().Bind(configuration.GetSection(CapatazOptions.Section));
        // The interrupt grace is process-wide: applied as soon as the options are first resolved.
        services.PostConfigure<CapatazOptions>(o =>
            Capataz.Core.Processes.ProcessRunner.InterruptGrace = TimeSpan.FromSeconds(Math.Max(0, o.InterruptGraceSeconds)));
        // The binder appends to a list that has defaults: every configured list replaces them instead.
        services.PostConfigure<CapatazOptions>(o => ConfiguredLists.Apply(o, configuration.GetSection(CapatazOptions.Section)));
        services.PostConfigure<CapatazOptions>(Capataz.Core.Profiles.Apply);
        services.PostConfigure<CapatazOptions>(RegisterKeyVariables);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(sp =>
            new DataPaths(sp.GetRequiredService<IOptions<CapatazOptions>>().Value.DataDirectory ?? DataPaths.DefaultRoot()));
        services.AddSingleton(sp => new RemoteToken(sp.GetRequiredService<DataPaths>().Root));
        services.AddSingleton(sp => new RemoteGrants(
            sp.GetRequiredService<DataPaths>().Root, sp.GetRequiredService<RemoteToken>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new AuditLog(sp.GetRequiredService<DataPaths>().Root));
        services.AddSingleton<RemoteLimiter>();
        services.AddSingleton(sp => new DataBackup(sp.GetRequiredService<DataPaths>().Root,
            sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Backup, sp.GetRequiredService<TimeProvider>()));
        services.AddHostedService<BackupHostedService>();
        services.AddDbContextFactory<CapatazDbContext>((sp, o) =>
            o.UseSqlite($"Data Source={sp.GetRequiredService<DataPaths>().DatabasePath}")
                .AddInterceptors(new SqlitePragmaInterceptor()));
        services.AddSingleton<ToolCallRecorder>();
        services.AddSingleton<StartupConcurrency>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<CapatazOptions>>().Value;
            var available = ConcurrencyPlanner.AvailableMemoryBytes();
            var concurrency = ConcurrencyPlanner.Decide(
                o.MaxConcurrency, o.AutoConcurrency, available, o.ConcurrencyReserveMb, o.ConcurrencyPerWorkerMb);
            sp.GetRequiredService<ILogger<TaskRunner>>().LogInformation(
                "Concurrency: {Concurrency} (configured {Configured}, auto {Auto}, free RAM {FreeMb} MB)",
                concurrency, o.MaxConcurrency, o.AutoConcurrency, available is null ? "unknown" : (available.Value / 1048576).ToString());
            return new StartupConcurrency(concurrency);
        });
        // The same limit as the task runner: repairs, direct answers and critics run processes outside the queue.
        services.AddSingleton(sp => new ProcessSlots(sp.GetRequiredService<StartupConcurrency>().Value));
        // Recalculates that limit while running, as the free RAM changes.
        services.AddSingleton<ConcurrencyMonitor>();
        services.AddSingleton<IEventStore, SqliteEventStore>();
        services.AddSingleton<IEventReader>(sp => sp.GetRequiredService<IEventStore>());
        services.AddSingleton(new GitClient());
        services.AddSingleton<WorktreeReaper>();
        services.AddSingleton(sp => new WorktreeManager(sp.GetRequiredService<GitClient>(), sp.GetRequiredService<WorktreeReaper>())
        {
            Mergiraf = WorktreeManager.ResolveMergiraf(sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Mergiraf),
        });

        services.AddProviders(configuration);
        services.AddBudget(configuration);
        services.AddWorkspaces(configuration);
        services.AddJobs(configuration);
        services.AddArtifacts();
        services.AddFleet();

        // Hosted services start in order, and before the server accepts requests; they stop in reverse order,
        // so running jobs are interrupted (and their tasks cancelled) while the task runner is still alive.
        services.AddSingleton(_ => new UpdateStatusStore(Capataz.Cli.Install.CurrentVersion.Get()));
        services.AddSingleton(_ =>
        {
            var http = new HttpClient();
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Capataz-Update");
            return new Capataz.Cli.Install.ReleaseFeed(http);
        });
        // First, so it is the last to stop: what the others discard on the way down is still deleted.
        services.AddHostedService<WorktreeReaperHostedService>();
        services.AddHostedService<InitializerHostedService>();
        // After the initializer: the sweep reads the event log.
        services.AddHostedService<ArtifactReaperHostedService>();
        services.AddHostedService<UsageWarmUpHostedService>();
        services.AddHostedService<TaskRunnerHostedService>();
        services.AddHostedService(sp => sp.GetRequiredService<ConcurrencyMonitor>());
        services.AddHostedService<JobRunnerHostedService>();
        services.AddHostedService<WebhookNotifierService>();
        services.AddHostedService<JobSummaryCacheHostedService>();
        services.AddHostedService<RepoMemoryService>();
        services.AddHostedService<WorkspaceInstructionsService>();
        services.AddHostedService<ThreadTitleService>();
        services.AddHostedService<UpdateCheckService>();
        services.AddHostedService(sp => sp.GetRequiredService<FleetSendService>());
        // Last, so their hosted services start after the job runner.
        services.AddHooks();
        services.AddGitHubLoop();
        services.AddBrowserChecks();
        return services;
    }

    /// <summary>The configured variables that hold provider keys: agent processes do not inherit them.</summary>
    private static void RegisterKeyVariables(CapatazOptions o)
    {
        string[] providers = ["gemini", "openrouter", "dsh", "anthropic", .. o.OpenAiCompatible.Keys];
        WorkerEnvironment.Register(providers.SelectMany(p => ProviderKeys.Variables(p, o)));
        WorkerEnvironment.Register(o.Usage.Meters.Values.Select(m => m.ApiKeyVariable ?? ""));
        DshWorker.ConfiguredKeyVariable = ProviderKeys.Variables("dsh", o)[0];
    }

    /// <summary>The job kinds and the files jobs deliver. Comes after the jobs.</summary>
    private static void AddArtifacts(this IServiceCollection services)
    {
        services.AddSingleton<IKindRegistry, KindRegistry>();
        // One instance: the store serializes its writes.
        services.AddSingleton<ArtifactStore>();
        services.AddSingleton<ArtifactCollector>();
        services.AddSingleton<ArtifactReaper>();
    }

    /// <summary>
    /// What an ACP agent may read outside its worktree: the logs, the database and the worker health of the data
    /// directory; never the configuration or the remote token.
    /// </summary>
    public static IReadOnlyList<string> ReadableOutside(DataPaths paths) =>
    [
        paths.LogsDirectory,
        paths.DatabasePath,
        paths.DatabasePath + "-wal",
        paths.DatabasePath + "-shm",
        Path.Combine(paths.Root, "health.json"),
        .. ToolchainDirectories(),
    ];

    /// <summary>
    /// What an agent looks up in the SDKs and package caches of the machine; only the folders that exist. Never a folder that
    /// also holds a configuration with tokens (npm's <c>etc/npmrc</c>, pnpm's <c>config/rc</c>): of those, only the packages.
    /// </summary>
    public static IEnumerable<string> ToolchainDirectories()
    {
        static string? Under(Environment.SpecialFolder folder, params string[] parts) =>
            Environment.GetFolderPath(folder) is { Length: > 0 } root ? Path.Combine([root, .. parts]) : null;

        // On Linux the executable may sit in /usr/bin: a folder without an sdk is not an installation.
        var dotnet = new[]
        {
            Environment.GetEnvironmentVariable("DOTNET_ROOT"),
            Path.GetDirectoryName(Capataz.Core.Processes.ExecutableResolver.Resolve("dotnet")),
            Under(Environment.SpecialFolder.ProgramFiles, "dotnet"),
        }.Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(Path.Combine(d, "sdk")));

        return dotnet.Concat(
            [
                Environment.GetEnvironmentVariable("NUGET_PACKAGES"),
                Under(Environment.SpecialFolder.UserProfile, ".nuget", "packages"),
                Under(Environment.SpecialFolder.ApplicationData, "npm", "node_modules"),
                Under(Environment.SpecialFolder.LocalApplicationData, "pnpm", "store"),
                Under(Environment.SpecialFolder.LocalApplicationData, "pnpm", "global"),
            ])
            .Where(d => !string.IsNullOrWhiteSpace(d) && Path.IsPathFullyQualified(d) && Directory.Exists(d))
            .Select(d => Path.TrimEndingDirectorySeparator(Path.GetFullPath(d!)))
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }

    /// <summary>The Copilot worker when it is enabled and its executable resolves on PATH; otherwise none.</summary>
    public static IEnumerable<IWorker> CopilotWorkers(CopilotOptions o, TimeProvider time, SandboxOptions? sandbox = null) =>
        o.Enabled && !string.IsNullOrWhiteSpace(o.Executable) && Capataz.Core.Processes.ExecutableResolver.Resolve(o.Executable) is not null
            ? [new CopilotWorker(o, time) { Sandbox = sandbox }]
            : [];

    /// <summary>The OpenCode worker when it is enabled and its executable resolves on PATH; otherwise none.</summary>
    public static IEnumerable<IWorker> OpenCodeWorkers(
        OpenCodeOptions o, TimeProvider time, DataPaths paths, OpenRouterGateway gateway, IFreeQuotaTracker? freeQuota = null,
        IModelQuarantine? quarantine = null, IModelCatalogDiscovery? catalog = null) =>
        o.Enabled && !string.IsNullOrWhiteSpace(o.Executable) && Capataz.Core.Processes.ExecutableResolver.Resolve(o.Executable) is not null
            ? [new OpenCodeWorker(o, time, databasePath: paths.OpenCodeDatabase, gateway: gateway, freeQuota: freeQuota,
                quarantine: quarantine, catalog: catalog)]
            : [];
}

internal sealed class InitializerHostedService(CapatazInitializer initializer) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => initializer.InitializeAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => initializer.CheckpointAsync(cancellationToken);
}

/// <summary>Deletes at startup the discarded worktrees a previous run left; at shutdown, waits a little for the pending ones.</summary>
internal sealed class WorktreeReaperHostedService(WorktreeReaper reaper, DataPaths paths) : IHostedService
{
    private static readonly TimeSpan DrainLimit = TimeSpan.FromSeconds(5);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Sweep(paths.WorktreesDirectory);
        Sweep(paths.VerifyDirectory);
        Sweep(Path.Combine(paths.Root, "qworktrees"));
        var pool = Path.Combine(paths.VerifyDirectory, "verify-pool");
        if (Directory.Exists(pool))
        {
            foreach (var repository in Directory.GetDirectories(pool))
                Sweep(repository);
        }
        return Task.CompletedTask;
    }

    /// <summary>Every folder that holds worktrees has a trash and a dependency shelf of its own, and the shelf a trash.</summary>
    private void Sweep(string worktreesDirectory)
    {
        reaper.SweepLeftovers(worktreesDirectory);
        reaper.SweepLeftovers(Path.Combine(worktreesDirectory, DependencyShelf.Folder));
        DependencyShelf.DiscardExpired(worktreesDirectory, reaper);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await reaper.DrainAsync().WaitAsync(DrainLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // The next startup sweeps what is left.
        }
    }
}

/// <summary>Removes the artifacts that are no longer to be kept, at startup and once a day.</summary>
internal sealed class ArtifactReaperHostedService(
    ArtifactReaper reaper, TimeProvider time, ILogger<ArtifactReaperHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The sweep does not hold the startup.
        await Task.Yield();
        using var timer = new PeriodicTimer(Interval, time);
        do
        {
            try
            {
                var removed = await reaper.SweepAsync(stoppingToken).ConfigureAwait(false);
                if (removed > 0)
                    logger.LogInformation("Removed {Count} artifacts", removed);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not sweep the artifacts");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}

/// <summary>The task concurrency decided at startup: the initial limit of the process slots.</summary>
internal sealed record StartupConcurrency(int Value);

/// <summary>Creates the job list cache at startup, so it follows the events from the first one.</summary>
internal sealed class JobSummaryCacheHostedService : IHostedService
{
    public JobSummaryCacheHostedService(JobSummaryCache cache) => ArgumentNullException.ThrowIfNull(cache);

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Starts the first reading of the quotas, so the router has it early; it does not hold the startup.</summary>
internal sealed class UsageWarmUpHostedService(ClaudeUsageReader claude, CodexUsageReader codex, AntigravityUsageReader agy) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        claude.Peek();
        codex.Peek();
        agy.Peek();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Puts back to run the jobs the last shutdown left, and ends the running ones when the server stops. They end before any other
/// service stops: the web server, the first to, waits for its open connections, and one that follows a job stays open until the
/// job ends. Meanwhile the port would be free for the next server, with the jobs of this one still running.
/// </summary>
/// <summary>
/// Puts back the jobs the previous run left waiting. Each one runs git, so a long queue takes a while: it is done in the
/// background, once the server already answers.
/// </summary>
internal sealed class JobRunnerHostedService(
    JobRunnerHost host,
    CapatazInitializer initializer,
    JobService jobService,
    ProjectPauses pauses,
    IOptions<CapatazOptions> options,
    ILogger<JobRunnerHostedService> logger) : IHostedLifecycleService
{
    private readonly CancellationTokenSource _stopping = new();
    private Task _recovery = Task.CompletedTask;

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Called after the web server bound its port: a server that could not do it never touches the jobs.</summary>
    public Task StartedAsync(CancellationToken cancellationToken)
    {
        _recovery = Task.Run(() => RecoverAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task RecoverAsync(CancellationToken ct)
    {
        // The interrupted ones first: they had already started. A job that only waited for quota goes back to the wait,
        // whatever the option says.
        var resumable = options.Value.AutoResumeInterrupted
            ? initializer.WaitingJobIds.Union(initializer.AutoResumeJobIds)
            : initializer.WaitingJobIds;
        foreach (var jobId in resumable)
        {
            if (ct.IsCancellationRequested)
                return;
            try
            {
                if (await pauses.KeepForLaterAsync(jobId, ct).ConfigureAwait(false))
                    continue;
                var resumed = await jobService.ResumeAsync(jobId, ct).ConfigureAwait(false);
                logger.LogInformation("Auto-resumed interrupted job {JobId}: {Status}", jobId, resumed.Status);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not auto-resume interrupted job {JobId}", jobId);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        foreach (var jobId in initializer.DeferredJobIds)
        {
            if (ct.IsCancellationRequested)
                return;
            try
            {
                if (await jobService.ReadmitAsync(jobId, ct).ConfigureAwait(false))
                    logger.LogInformation("Deferred job {JobId} is waiting again", jobId);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not put deferred job {JobId} back in the wait", jobId);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        // Before the host stops: a job put back after that would not be waited for.
        await _recovery.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await host.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A request the web server was still answering may have started another job, already cancelled.</summary>
    public Task StopAsync(CancellationToken cancellationToken) => host.StopAsync(cancellationToken);

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class TaskRunnerHostedService(TaskRunner runner) : BackgroundService, IHostedLifecycleService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => runner.RunAsync(stoppingToken);

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// The tasks stop before the web server does: it waits for its open connections, and a task still running then would run
    /// in this server and again in the next one, which puts it back in the queue.
    /// </summary>
    public Task StoppingAsync(CancellationToken cancellationToken) => StopAsync(cancellationToken);

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
