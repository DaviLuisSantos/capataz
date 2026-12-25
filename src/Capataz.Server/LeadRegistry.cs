using System.Collections.Concurrent;
using Capataz.Core;
using Capataz.Core.Completions;
using Capataz.Core.Contracts;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

/// <summary>
/// The leads by provider name, built on first use and kept: the one cache of leads, for the configured lead, its reserve
/// and the extra ones the router picks. A new lead needs its class, its options and one line in the factory table.
/// </summary>
internal sealed class LeadRegistry(
    IOptions<CapatazOptions> options, RateLimitTelemetry telemetry, IGeminiClient gemini, IOpenRouterClient openRouter, WorkerRegistry workers,
    AnthropicCompletion anthropic)
{
    private readonly ConcurrentDictionary<string, ILead?> _leads = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The built-in leads by name; each returns null when it cannot exist with the current options.</summary>
    private readonly IReadOnlyDictionary<string, Func<CapatazOptions, ILead?>> _factories = new Dictionary<string, Func<CapatazOptions, ILead?>>(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = o => new ClaudeLead(options: o.Lead, telemetry: telemetry),
        ["codex"] = o => new CodexLead(new CodexLeadOptions
        {
            Executable = o.CodexExecutable,
            Model = o.Lead.CodexModel,
            TimeoutSeconds = o.Lead.TimeoutSeconds,
            Price = o.CodexPrice,
        }),
        ["dsh"] = o => new DshLead(new DshLeadOptions
        {
            Executable = o.Dsh.Executable,
            Model = o.Lead.DshModel,
            TimeoutSeconds = o.Lead.TimeoutSeconds,
            Price = o.Lead.DshPrice,
        }),
        ["openrouter"] = _ => new OpenRouterLead(openRouter, options),
        [AnthropicOptions.ProviderName] = o => o.Anthropic.Enabled ? new AnthropicLead(anthropic, o) : null,
    };

    /// <summary>
    /// The leads a job may turn to when the configured ones fail: the built-in leads, then the ACP agents; a disabled one
    /// still gives no lead. The Anthropic API is left out unless the user put it in the order (<see cref="WorkerDefaults.IsAutomatic"/>).
    /// </summary>
    public IReadOnlyList<string> Names =>
        [.. _factories.Keys.Where(name => WorkerDefaults.IsAutomatic(name, options.Value)), "gemini",
            .. workers.Names.Where(name => workers.Find(name) is AcpWorker)];

    /// <summary>The lead for a provider name ("claude", "codex", "dsh", "gemini", "openrouter", "anthropic", or an ACP/Antigravity profile); null for an unknown or disabled one.</summary>
    public ILead? Get(string? provider) => _leads.GetOrAdd(provider?.Trim() ?? "", Create);

    private ILead? Create(string provider)
    {
        var o = options.Value;
        var key = provider.ToLowerInvariant();
        if (key is "claude" or "codex" or "dsh" && !WorkerDefaults.IsEnabled(key, o))
            return null;
        if (key.Length > 0
            && (o.Antigravity.Profiles.ContainsKey(key) || o.AcpWorkers.ContainsKey(key))
            && WorkerDefaults.IsEnabled(key, o)
            && workers.Find(key) is AcpWorker acpWorker)
            return new AcpLead(acpWorker.Name, acpWorker, options);
        // Gemini asks the registry whether its reserve lead exists before giving up its own light model.
        if (key == "gemini")
            return new GeminiLead(gemini, options, reserve: Get);
        if (_factories.TryGetValue(key, out var factory))
            return factory(o);
        return workers.Find(provider) is AcpWorker registeredAcp && WorkerDefaults.IsEnabled(registeredAcp.Name, o)
            ? new AcpLead(registeredAcp.Name, registeredAcp, options)
            : null;
    }
}
