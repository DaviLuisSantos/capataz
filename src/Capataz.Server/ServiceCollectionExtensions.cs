using Capataz.Core;
using Capataz.Core.Approvals;
using Capataz.Core.Budget;
using Capataz.Core.Config;
using Capataz.Core.Stats;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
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
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(sp =>
            new DataPaths(sp.GetRequiredService<IOptions<CapatazOptions>>().Value.DataDirectory ?? DataPaths.DefaultRoot()));
        services.AddSingleton(sp => new RemoteToken(sp.GetRequiredService<DataPaths>().Root));
        services.AddDbContextFactory<CapatazDbContext>((sp, o) =>
            o.UseSqlite($"Data Source={sp.GetRequiredService<DataPaths>().DatabasePath}"));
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
        services.AddSingleton(new GitClient());
        services.AddSingleton(sp => new WorktreeManager(sp.GetRequiredService<GitClient>())
        {
            Mergiraf = WorktreeManager.ResolveMergiraf(sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Mergiraf),
        });

        services.AddProviders(configuration);
        services.AddBudget(configuration);
        services.AddWorkspaces(configuration);
        services.AddJobs(configuration);

        // Hosted services start in order, and before the server accepts requests; they stop in reverse order,
        // so running jobs are interrupted (and their tasks cancelled) while the task runner is still alive.
        services.AddHostedService<InitializerHostedService>();
        services.AddHostedService<UsageWarmUpHostedService>();
        services.AddHostedService<TaskRunnerHostedService>();
        services.AddHostedService(sp => sp.GetRequiredService<ConcurrencyMonitor>());
        services.AddHostedService<JobRunnerHostedService>();
        services.AddHostedService<WebhookNotifierService>();
        services.AddHostedService<JobSummaryCacheHostedService>();
        services.AddHostedService<RepoMemoryService>();
        services.AddHostedService<WorkspaceInstructionsService>();
        services.AddHostedService<ThreadTitleService>();
        return services;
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
    ];

    /// <summary>The Copilot worker when it is enabled and its executable resolves on PATH; otherwise none.</summary>
    public static IEnumerable<IWorker> CopilotWorkers(CopilotOptions o, TimeProvider time) =>
        o.Enabled && !string.IsNullOrWhiteSpace(o.Executable) && Capataz.Core.Processes.ExecutableResolver.Resolve(o.Executable) is not null
            ? [new CopilotWorker(o, time)]
            : [];

    /// <summary>The OpenCode worker when it is enabled and its executable resolves on PATH; otherwise none.</summary>
    public static IEnumerable<IWorker> OpenCodeWorkers(OpenCodeOptions o, TimeProvider time, DataPaths paths) =>
        o.Enabled && !string.IsNullOrWhiteSpace(o.Executable) && Capataz.Core.Processes.ExecutableResolver.Resolve(o.Executable) is not null
            ? [new OpenCodeWorker(o, time, databasePath: paths.OpenCodeDatabase)]
            : [];

    /// <summary>The list the configuration sets under the Capataz section; null when it sets none.</summary>
    /// <summary>The lead for a provider name ("claude", "codex", "dsh", "gemini", "openrouter", or an ACP/Antigravity profile); null for an unknown name.</summary>
    private static ILead? CreateLead(
        IOptions<CapatazOptions> options, string? provider, RateLimitTelemetry? telemetry = null, IGeminiClient? gemini = null,
        IOpenRouterClient? openRouter = null, WorkerRegistry? workers = null)
    {
        var o = options.Value;
        var key = provider?.Trim().ToLowerInvariant();
        if (key is "claude" or "codex" or "dsh" && !WorkerDefaults.IsEnabled(key, o))
            return null;
        if (!string.IsNullOrEmpty(key)
            && (o.Antigravity.Profiles.ContainsKey(key) || o.AcpWorkers.ContainsKey(key))
            && WorkerDefaults.IsEnabled(key, o)
            && workers?.Find(key) is AcpWorker acpWorker)
            return new AcpLead(acpWorker.Name, acpWorker, options);
        return key switch
        {
            "claude" => new ClaudeLead(options: o.Lead, telemetry: telemetry),
            "codex" => new CodexLead(new CodexLeadOptions
            {
                Executable = o.CodexExecutable,
                Model = o.Lead.CodexModel,
                TimeoutSeconds = o.Lead.TimeoutSeconds,
                Price = o.CodexPrice,
            }),
            "dsh" => new DshLead(new DshLeadOptions
            {
                Executable = o.Dsh.Executable,
                Model = o.Lead.DshModel,
                TimeoutSeconds = o.Lead.TimeoutSeconds,
                Price = o.Lead.DshPrice,
            }),
            "gemini" => gemini is null ? null : new GeminiLead(gemini, options),
            "openrouter" => openRouter is null ? null : new OpenRouterLead(openRouter, options),
            _ => workers?.Find(provider?.Trim() ?? "") is AcpWorker registeredAcp && WorkerDefaults.IsEnabled(registeredAcp.Name, o)
                ? new AcpLead(registeredAcp.Name, registeredAcp, options)
                : null,
        };
    }
}

internal sealed class InitializerHostedService(CapatazInitializer initializer) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => initializer.InitializeAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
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

internal sealed class JobRunnerHostedService(
    JobRunnerHost host,
    CapatazInitializer initializer,
    JobService jobService,
    IOptions<CapatazOptions> options,
    ILogger<JobRunnerHostedService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var jobId in initializer.DeferredJobIds)
        {
            try
            {
                if (await jobService.ReadmitAsync(jobId, cancellationToken).ConfigureAwait(false))
                    logger.LogInformation("Deferred job {JobId} is waiting for idle quota again", jobId);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not put deferred job {JobId} back in the wait", jobId);
            }
        }

        if (!options.Value.AutoResumeInterrupted || initializer.InterruptedJobIds.Count == 0)
            return;

        foreach (var jobId in initializer.InterruptedJobIds)
        {
            try
            {
                var resumed = await jobService.ResumeAsync(jobId, cancellationToken).ConfigureAwait(false);
                logger.LogInformation("Auto-resumed interrupted job {JobId}: {Status}", jobId, resumed.Status);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not auto-resume interrupted job {JobId}", jobId);
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => host.StopAsync(cancellationToken);
}

internal sealed class TaskRunnerHostedService(TaskRunner runner) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => runner.RunAsync(stoppingToken);
}
