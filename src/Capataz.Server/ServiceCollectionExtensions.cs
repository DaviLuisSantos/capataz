using Capataz.Core;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddCapataz(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<CapatazOptions>().Bind(configuration.GetSection(CapatazOptions.Section));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(sp =>
            new DataPaths(sp.GetRequiredService<IOptions<CapatazOptions>>().Value.DataDirectory ?? DataPaths.DefaultRoot()));
        services.AddDbContextFactory<CapatazDbContext>((sp, o) =>
            o.UseSqlite($"Data Source={sp.GetRequiredService<DataPaths>().DatabasePath}"));

        services.AddSingleton<TaskEventHub>();
        services.AddSingleton<IEventStore, SqliteEventStore>();
        services.AddSingleton(new GitClient());
        services.AddSingleton<WorktreeManager>();
        services.AddSingleton<Verifier>();

        services.AddSingleton<IWorker>(sp =>
            new CodexWorker(new CodexWorkerOptions { Executable = sp.GetRequiredService<IOptions<CapatazOptions>>().Value.CodexExecutable }));
        services.AddSingleton<IWorker>(sp =>
            new DshWorker(sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Dsh, sp.GetRequiredService<TimeProvider>()));
        if (configuration.GetValue<bool>($"{CapatazOptions.Section}:{nameof(CapatazOptions.EnableFakeWorker)}"))
            services.AddSingleton<IWorker>(new FakeWorker());
        services.AddSingleton<WorkerRegistry>();

        services.AddSingleton<TaskQueue>();
        services.AddSingleton<TaskOrchestrator>();
        services.AddSingleton<TaskService>();
        services.AddSingleton<CapatazInitializer>();
        services.AddSingleton(sp => new TaskRunner(
            sp.GetRequiredService<TaskQueue>(),
            sp.GetRequiredService<TaskOrchestrator>(),
            sp.GetRequiredService<IOptions<CapatazOptions>>().Value.MaxConcurrency,
            sp.GetRequiredService<ILogger<TaskRunner>>()));

        services.AddSingleton<ILead>(sp => new ClaudeLead(sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Lead));
        services.AddSingleton<ISubtaskRunner, QueuedSubtaskRunner>();
        services.AddSingleton<JobScheduler>();
        services.AddSingleton<JobRunner>();
        services.AddSingleton<JobRunnerHost>();
        services.AddSingleton<JobService>();

        // Hosted services start in order, and before the server accepts requests; they stop in reverse order,
        // so running jobs are interrupted (and their tasks cancelled) while the task runner is still alive.
        services.AddHostedService<InitializerHostedService>();
        services.AddHostedService<TaskRunnerHostedService>();
        services.AddHostedService<JobRunnerHostedService>();
        return services;
    }
}

internal sealed class InitializerHostedService(CapatazInitializer initializer) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => initializer.InitializeAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class JobRunnerHostedService(JobRunnerHost host) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => host.StopAsync(cancellationToken);
}

internal sealed class TaskRunnerHostedService(TaskRunner runner) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => runner.RunAsync(stoppingToken);
}
