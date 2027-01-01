using Capataz.Core;
using Capataz.Core.Approvals;
using Capataz.Core.Budget;
using Capataz.Core.Completions;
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
        services.AddSingleton<IModelQuarantine>(sp =>
            new FileModelQuarantine(Path.Combine(sp.GetRequiredService<DataPaths>().Root, "model-quarantine.json")));
        services.AddSingleton(sp => new OpenRouterGateway(
            quota: sp.GetRequiredService<IFreeQuotaTracker>(), time: sp.GetRequiredService<TimeProvider>(),
            options: sp.GetRequiredService<IOptions<CapatazOptions>>().Value.OpenRouter,
            quarantine: sp.GetRequiredService<IModelQuarantine>()));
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
        {
            var o = sp.GetRequiredService<IOptions<CapatazOptions>>().Value;
            return new DshWorker(options: o.Dsh, time: sp.GetRequiredService<TimeProvider>(),
                balance: sp.GetRequiredService<IWorkerBalance>())
            { Sandbox = o.Sandbox };
        });
        if (configuration.GetValue($"{CapatazOptions.Section}:Gemini:Enabled", new CapatazOptions().Gemini.Enabled))
            services.AddSingleton<IWorker>(sp =>
                new GeminiWorker(sp.GetRequiredService<IOptions<CapatazOptions>>(), time: sp.GetRequiredService<TimeProvider>(),
                    freeQuota: sp.GetRequiredService<IFreeQuotaTracker>()));
        if (configuration.GetValue<bool>($"{CapatazOptions.Section}:{nameof(CapatazOptions.EnableFakeWorker)}"))
            services.AddSingleton<IWorker>(new FakeWorker());
        // Claude as a subtask worker: only a routed or explicit choice puts it in a job's allowed workers.
        services.AddSingleton<IWorker>(sp => sp.GetRequiredService<ClaudeWorker>());
        // The same CLI billed to the Anthropic API key; the registry leaves it out while it is off.
        services.AddSingleton<IWorker>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<CapatazOptions>>().Value;
            return new AnthropicWorker(o.Anthropic, o.ClaudeWorker, sp.GetRequiredService<AnthropicSpend>(),
                sp.GetRequiredService<TimeProvider>(), Environment.GetEnvironmentVariable);
        });
        services.AddSingleton<IWorkerCatalog, WorkerCatalog>();
        services.AddSingleton<LeadRegistry>();
        services.AddSingleton<ILead>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<CapatazOptions>>();
            var leads = sp.GetRequiredService<LeadRegistry>();
            return leads.Get(opts.Value.Lead.Provider)
                ?? leads.Get("claude")
                ?? new ClaudeLead(options: opts.Value.Lead, telemetry: sp.GetRequiredService<RateLimitTelemetry>());
        });
        // The escalation worker is the registry's "claude" under its own key, so it can be replaced separately.
        services.AddSingleton(sp => new ClaudeLiveSessions(time: sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new ClaudeWorker(
            options: sp.GetRequiredService<IOptions<CapatazOptions>>().Value.ClaudeWorker, telemetry: sp.GetRequiredService<RateLimitTelemetry>(),
            live: sp.GetRequiredService<ClaudeLiveSessions>()));
        // Model catalog discovery service for discovering available models from providers
        services.AddSingleton<IModelCatalogDiscovery>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<CapatazOptions>>().Value;
            return new ModelCatalogDiscoveryService(
                time: sp.GetRequiredService<TimeProvider>(),
                openRouterOptions: o.OpenRouter.Enabled ? sp.GetRequiredService<IOptions<OpenRouterOptions>>() : null,
                geminiOptions: o.Gemini.Enabled ? sp.GetRequiredService<IOptions<GeminiOptions>>() : null,
                ollamaOptions: o.Ollama.Enabled ? sp.GetRequiredService<IOptions<OllamaOptions>>() : null,
                openCodeOptions: o.OpenCode.Enabled ? sp.GetRequiredService<IOptions<OpenCodeOptions>>() : null);
        });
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
                .. CopilotWorkers(o.Copilot, sp.GetRequiredService<TimeProvider>(), o.Sandbox),
                // OpenCode CLI over the free OpenRouter models, under the same condition.
                .. OpenCodeWorkers(o.OpenCode, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<DataPaths>(),
                    sp.GetRequiredService<OpenRouterGateway>(), sp.GetRequiredService<IFreeQuotaTracker>(),
                    sp.GetRequiredService<IModelQuarantine>(), sp.GetRequiredService<IModelCatalogDiscovery>()),
                // The free models without a CLI in the middle, off until Capataz:FreeHttp:Enabled.
                new FreeHttpWorker(o, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IFreeQuotaTracker>(),
                    sp.GetRequiredService<IModelQuarantine>()),
                // Workers declared only by configuration (Workers:<name>:Command); one with a built-in name replaces it.
                .. o.Workers
                    .Where(w => w.Value.Command is not null)
                    .Select(w => new CommandWorker(w.Key, w.Value.Command!)),
                .. o.AcpWorkers
                    .Where(w => !string.IsNullOrWhiteSpace(w.Value.Executable))
                    .Select(w => new AcpWorker(w.Key, w.Value, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<AcpProcessPool>(), readable)
                    { Sandbox = o.Sandbox }),
                // One ACP worker (`agy acp`) per configured Antigravity profile (agy-sonnet, agy-gemini...).
                .. o.Antigravity.Profiles
                    .Select(w => new AcpWorker(w.Key,
                        AntigravityAcp.ToAcpOptions(o.Antigravity, w.Value),
                        sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<AcpProcessPool>(), readable)
                    { Sandbox = o.Sandbox }),
            ];
            return new WorkerRegistry(allWorkers.Where(w => WorkerDefaults.IsEnabled(w.Name, o)));
        });
        AddCompletions(services);
    }

    /// <summary>One <see cref="ITextCompletion"/> per provider, found by name in the <see cref="TextCompletionRegistry"/>.</summary>
    private static void AddCompletions(IServiceCollection services)
    {
        services.AddSingleton<ITextCompletion>(sp =>
            new ClaudeCompletion(sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Lead.Executable));
        services.AddSingleton<ITextCompletion>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<CapatazOptions>>().Value;
            return new CodexCompletion(
                o.CodexExecutable, o.CodexPrice, sp.GetRequiredService<TimeProvider>(), sp.GetService<CodexAppServerClient>());
        });
        services.AddSingleton<ITextCompletion>(sp =>
        {
            var dsh = sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Dsh;
            return new DshCompletion(dsh.Executable, dsh.Price, sp.GetRequiredService<TimeProvider>());
        });
        services.AddSingleton<ITextCompletion, OllamaCompletion>();
        services.AddSingleton<ITextCompletion, GeminiCompletion>();
        services.AddSingleton<ITextCompletion, OpenRouterCompletion>();
        services.AddSingleton(sp => new AnthropicCompletion(
            sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Anthropic, sp.GetRequiredService<AnthropicSpend>(),
            Environment.GetEnvironmentVariable));
        services.AddSingleton<ITextCompletion>(sp => sp.GetRequiredService<AnthropicCompletion>());
        services.AddSingleton(sp =>
        {
            var workers = sp.GetRequiredService<WorkerRegistry>();
            var o = sp.GetRequiredService<IOptions<CapatazOptions>>().Value;
            var time = sp.GetRequiredService<TimeProvider>();
            var quota = sp.GetRequiredService<IFreeQuotaTracker>();
            // One per entry, enabled or not: IsAvailable decides. Each has its own client, without the HttpClient timeout.
            var compatible = o.OpenAiCompatible.Select(entry => new OpenAiCompatibleCompletion(new OpenAiCompatibleClient(
                entry.Key, entry.Value, time, Environment.GetEnvironmentVariable,
                new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, quota)));
            // The ACP agents come from the configuration; first, so a built-in provider keeps its name.
            return new TextCompletionRegistry(
            [
                .. workers.Names.Select(workers.Find).OfType<AcpWorker>()
                    .Select(w => new AcpCompletion(w, o.AcpWorkers.TryGetValue(w.Name, out var acp) && acp.Vision)),
                .. sp.GetServices<ITextCompletion>(),
                .. compatible,
            ], o);
        });
    }
}
