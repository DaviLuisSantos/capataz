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
    /// <summary>Workers, model clients and leads.</summary>
    private static void AddProviders(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<RateLimitTelemetry>();
        // One warm `codex app-server` for the workers and the quota reading; absent unless configured.
        services.AddSingleton<CodexAppServerClient>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<CapatazOptions>>().Value;
            return o.CodexUseAppServer
                ? new CodexAppServerClient(
                    o.CodexExecutable, TimeSpan.FromSeconds(Math.Max(1, o.CodexAppServerIdleSeconds)),
                    sp.GetRequiredService<ILoggerFactory>().CreateLogger<CodexAppServerClient>())
                : null!;
        });
        services.AddSingleton(sp => new AcpProcessPool(time: sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IOllamaClient>(sp => new OllamaClient(
            options: sp.GetRequiredService<IOptions<CapatazOptions>>(),
            time: sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IGeminiClient>(sp => new GeminiClient(
            options: sp.GetRequiredService<IOptions<CapatazOptions>>(),
            time: sp.GetRequiredService<TimeProvider>(),
            freeQuota: sp.GetRequiredService<IFreeQuotaTracker>()));
        services.AddSingleton<IOpenRouterClient>(sp => new OpenRouterClient(
            options: sp.GetRequiredService<IOptions<CapatazOptions>>(),
            time: sp.GetRequiredService<TimeProvider>(),
            freeQuota: sp.GetRequiredService<IFreeQuotaTracker>()));
        services.AddSingleton<IWebResearcher, GeminiWebResearcher>();
        services.AddSingleton<IWorker>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<CapatazOptions>>().Value;
            return new CodexWorker(
                options: new CodexWorkerOptions
                {
                    Executable = o.CodexExecutable,
                    Price = o.CodexPrice,
                    UseAppServer = o.CodexUseAppServer,
                    AppServerIdleSeconds = o.CodexAppServerIdleSeconds,
                    ReuseThreads = o.CodexAppServerReuseThreads,
                },
                timeProvider: sp.GetRequiredService<TimeProvider>(),
                appServer: sp.GetService<CodexAppServerClient>());
        });
        services.AddSingleton<IWorker>(sp =>
            new DshWorker(options: sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Dsh, time: sp.GetRequiredService<TimeProvider>(),
                balance: sp.GetRequiredService<IWorkerBalance>()));
        if (configuration.GetValue($"{CapatazOptions.Section}:Gemini:Enabled", new CapatazOptions().Gemini.Enabled))
            services.AddSingleton<IWorker>(sp =>
                new GeminiWorker(sp.GetRequiredService<IOptions<CapatazOptions>>(), time: sp.GetRequiredService<TimeProvider>(),
                    freeQuota: sp.GetRequiredService<IFreeQuotaTracker>()));
        if (configuration.GetValue<bool>($"{CapatazOptions.Section}:{nameof(CapatazOptions.EnableFakeWorker)}"))
            services.AddSingleton<IWorker>(new FakeWorker());
        // Claude as a subtask worker: only a routed or explicit choice puts it in a job's allowed workers.
        services.AddSingleton<IWorker>(sp => sp.GetRequiredService<ClaudeWorker>());
        services.AddSingleton<IWorkerCatalog, WorkerCatalog>();
        services.AddSingleton<ILead>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<CapatazOptions>>();
            var telemetry = sp.GetRequiredService<RateLimitTelemetry>();
            var gemini = sp.GetRequiredService<IGeminiClient>();
            var openRouter = sp.GetRequiredService<IOpenRouterClient>();
            var workers = sp.GetRequiredService<WorkerRegistry>();
            return CreateLead(opts, opts.Value.Lead.Provider, telemetry, gemini, openRouter, workers)
                ?? CreateLead(opts, "claude", telemetry, gemini, openRouter, workers)
                ?? new ClaudeLead(options: opts.Value.Lead, telemetry: telemetry);
        });
        // The escalation worker is the registry's "claude" under its own key, so it can be replaced separately.
        services.AddSingleton(sp => new ClaudeWorker(
            options: sp.GetRequiredService<IOptions<CapatazOptions>>().Value.ClaudeWorker, telemetry: sp.GetRequiredService<RateLimitTelemetry>()));
        services.AddKeyedSingleton<IWorker>(EscalationWorkerKey, (sp, _) => sp.GetRequiredService<ClaudeWorker>());
        services.AddSingleton<ILeadExplorer>(sp => sp.GetRequiredService<Scout>());
        services.AddSingleton(sp =>
        {
            var o = sp.GetRequiredService<IOptions<CapatazOptions>>().Value;
            var readable = ReadableOutside(sp.GetRequiredService<DataPaths>());
            IEnumerable<IWorker> allWorkers =
            [
                .. sp.GetServices<IWorker>(),
                // GitHub Copilot CLI over `copilot --acp`, only when enabled and its executable resolves.
                .. CopilotWorkers(o.Copilot, sp.GetRequiredService<TimeProvider>()),
                // OpenCode CLI over the free OpenRouter models, under the same condition.
                .. OpenCodeWorkers(o.OpenCode, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<DataPaths>()),
                // Workers declared only by configuration (Workers:<name>:Command); one with a built-in name replaces it.
                .. o.Workers
                    .Where(w => w.Value.Command is not null)
                    .Select(w => new CommandWorker(w.Key, w.Value.Command!)),
                .. o.AcpWorkers
                    .Where(w => !string.IsNullOrWhiteSpace(w.Value.Executable))
                    .Select(w => new AcpWorker(w.Key, w.Value, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<AcpProcessPool>(), readable)),
                // One ACP worker (`agy acp`) per configured Antigravity profile (agy-sonnet, agy-gemini...).
                .. o.Antigravity.Profiles
                    .Select(w => new AcpWorker(w.Key,
                        AntigravityAcp.ToAcpOptions(o.Antigravity, w.Value),
                        sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<AcpProcessPool>(), readable)),
            ];
            return new WorkerRegistry(allWorkers.Where(w => WorkerDefaults.IsEnabled(w.Name, o)));
        });
    }
}
