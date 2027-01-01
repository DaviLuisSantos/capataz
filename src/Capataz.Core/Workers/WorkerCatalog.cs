using Capataz.Core.Privacy;
using Capataz.Core.Processes;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Workers;

public enum WorkerBilling { Money, Subscription, Free }

/// <summary>
/// What a worker does with MCP servers. None: it cannot use them. TrustedOnly: it uses them but Capataz cannot stop a
/// call, so it only gets trusted servers. Gated: every call that is not pre-approved asks the user.
/// </summary>
public enum McpSupport { None, TrustedOnly, Gated }

/// <summary>Direct: never part of a plan. CheapRepair: may be rung 1. AnswersInPlace: answers in the repository folder.
/// SimpleOnly: a free or small model, preferred for simple tasks and the last choice for the others.</summary>
public sealed record WorkerEntry(string Name, string Description, WorkerBilling Billing, bool Shell, bool Network,
    IReadOnlyList<string> Models, IReadOnlyList<string> Efforts, int CostRank, string? QuotaSource,
    bool NeedsPlan, bool Direct, bool CheapRepair, bool AnswersInPlace, string? QuotaScope = null,
    string? ModelFamily = null, int? MaxContextTokens = null, bool Enabled = true, bool SimpleOnly = false,
    McpSupport Mcp = McpSupport.None);

public sealed record WorkerExclusion(string Name, string Reason);

public static class WorkerExclusions
{
    public const string NotRegistered = "not_registered", NoExecutable = "no_executable", Quota = "quota",
        Budget = "budget", CircuitOpen = "circuit_open", ContextTooSmall = "context_too_small", NoBalance = "no_balance",
        Disabled = "disabled", QuotaExhausted = "quota_exhausted", QuotaUnknown = "quota_unknown",
        Privacy = "privacy";

    /// <summary>Any quota reason.</summary>
    public static bool IsQuota(string reason) => reason is Quota or QuotaExhausted or QuotaUnknown;

    /// <summary>May return to an automatic choice that would otherwise be empty.</summary>
    public static bool CanComeBack(string reason) => reason is Quota or QuotaUnknown or Budget;

    /// <summary>The worker cannot run at all, whoever chose it: it is never offered, not even when the request named it.</summary>
    public static bool CannotRun(string reason) => reason is NotRegistered or NoExecutable or NoBalance or Disabled or Privacy;
}

public sealed record Eligibility(IReadOnlyList<WorkerEntry> Eligible, IReadOnlyList<WorkerExclusion> Excluded)
{
    /// <summary>
    /// What an automatic choice may still name when nobody is eligible: <paramref name="names"/> without the workers
    /// that cannot run or have no quota left; all of them when that leaves none.
    /// </summary>
    public IReadOnlyList<string> Fallback(IReadOnlyList<string> names)
    {
        var left = names.Where(name => !Excluded.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)
            && (WorkerExclusions.CannotRun(x.Reason) || x.Reason == WorkerExclusions.QuotaExhausted))).ToList();
        return left.Count > 0 ? left : names;
    }
}

public interface IWorkerCatalog
{
    /// <summary>Registered workers, ordered by CostRank.</summary>
    IReadOnlyList<WorkerEntry> All { get; }

    /// <summary>A registered worker outside the catalog gets a synthetic entry (Subscription, CostRank 50, no flags).</summary>
    WorkerEntry Get(string name);

    /// <summary><see cref="All"/> and the enabled workers that only run when named (<see cref="WorkerDefaults.IsAutomatic"/>).</summary>
    IReadOnlyList<WorkerEntry> Named => All;

    Task<Eligibility> EligibleAsync(IReadOnlyList<string> candidates, bool forceClaude, CancellationToken ct, int? promptTokens = null);
}

/// <summary>Real workers; fakes do not implement it, so no executable check applies to them.</summary>
public interface IExecutableWorker
{
    string Executable { get; }
}

/// <summary>
/// Defaults overridden by <see cref="CapatazOptions.Workers"/>. For what cannot depend on the catalog (signals and
/// budget, which the catalog consumes).
/// </summary>
public static class WorkerDefaults
{
    private static readonly string[] Efforts = ["low", "medium", "high"];

    /// <summary>The default <c>Workers:codex:Models</c>; the later ones are for harder work.</summary>
    public static readonly IReadOnlyList<string> CodexModels = ["gpt-6-luna", "gpt-5.6-terra"];

    private static readonly WorkerEntry[] Defaults =
    [
        new("dsh", "cheap (pay per use). Default for questions and ordinary changes. Has a shell.",
            WorkerBilling.Money, Shell: true, Network: false, Models: ["deepseek-flash", "deepseek-v4-pro"], Efforts: [], CostRank: 10, QuotaSource: null,
            NeedsPlan: true, Direct: false, CheapRepair: true, AnswersInPlace: true, ModelFamily: "deepseek", MaxContextTokens: 1_000_000),
        new("gemini", "Gemini REST API with tool calling. Cheap, has a shell and network.",
            WorkerBilling.Money, Shell: true, Network: true, Models: ["gemini-4-hydrogen", "gemini-4-carbon"], Efforts: [], CostRank: 10, QuotaSource: null,
            NeedsPlan: false, Direct: false, CheapRepair: true, AnswersInPlace: true, ModelFamily: "google", MaxContextTokens: 1_000_000),
        // Models checked on a ChatGPT account with codex-cli 0.169 (Dec/2026): the current fast one first, then the
        // balanced one for harder work. Override with Workers:codex:Models when the account offers others.
        new("codex", "flat subscription. For harder changes. Has no network access.",
            WorkerBilling.Subscription, Shell: false, Network: false, Models: CodexModels, Efforts: Efforts, CostRank: 20, QuotaSource: "codex",
            NeedsPlan: false, Direct: false, CheapRepair: true, AnswersInPlace: true, ModelFamily: "openai", MaxContextTokens: 272_000),
        // Models, family, context window and enablement follow Capataz:OpenCode (see Resolve).
        new(OpenCodeWorker.WorkerName, "OpenCode CLI over free OpenRouter models. For simple changes. Has a shell and network.",
            WorkerBilling.Subscription, Shell: true, Network: true, Models: [], Efforts: [], CostRank: 5, QuotaSource: "opencode",
            NeedsPlan: true, Direct: false, CheapRepair: true, AnswersInPlace: true, SimpleOnly: true),
        // Models, family and enablement follow Capataz:FreeHttp (see Resolve).
        new(FreeHttpWorker.WorkerName, "Free models called over HTTP, without a CLI. For simple changes. Edits files; has no shell and no network access.",
            WorkerBilling.Free, Shell: false, Network: false, Models: [], Efforts: [], CostRank: 5, QuotaSource: null,
            NeedsPlan: true, Direct: false, CheapRepair: true, AnswersInPlace: true, SimpleOnly: true),
        // Billed per use in AI credits since Jun/2026; the model family follows Capataz:Copilot:Model (see Resolve).
        new(CopilotWorker.WorkerName, "GitHub Copilot CLI (pay per use in AI credits since Jun/2026). For ordinary changes. Has a shell.",
            WorkerBilling.Money, Shell: true, Network: true, Models: [], Efforts: [], CostRank: 25, QuotaSource: null,
            NeedsPlan: false, Direct: false, CheapRepair: false, AnswersInPlace: false),
        new("claude", "expensive. Only for difficult or risky work. Has no shell and no network access.",
            WorkerBilling.Subscription, Shell: false, Network: false, Models: ["haiku", "sonnet", "opus"], Efforts: ["low", "medium", "high", "xhigh", "max"], CostRank: 90, QuotaSource: "claude",
            NeedsPlan: false, Direct: true, CheapRepair: false, AnswersInPlace: true, ModelFamily: "anthropic", MaxContextTokens: 1_000_000,
            Mcp: McpSupport.Gated),
        // The same CLI billed to an API key. Enablement follows Capataz:Anthropic (see Resolve). The efforts stop at
        // high, so an automatic choice never spends xhigh or max on the key.
        new(AnthropicOptions.ProviderName, "Claude Code billed per token to an Anthropic API key. Only when asked for by name. Has no shell and no network access.",
            WorkerBilling.Money, Shell: false, Network: false, Models: ["haiku", "sonnet"], Efforts: ["low", "medium", "high"], CostRank: 95, QuotaSource: null,
            NeedsPlan: false, Direct: false, CheapRepair: false, AnswersInPlace: true, ModelFamily: "anthropic", MaxContextTokens: 1_000_000,
            Mcp: McpSupport.Gated),
    ];

    /// <summary>
    /// Whether an automatic choice may take the worker. The Anthropic API spends money of its own, so it only enters when
    /// the user put it in the order of the workers; a request may always name it.
    /// </summary>
    public static bool IsAutomatic(string name, CapatazOptions options) =>
        !string.Equals(name, AnthropicOptions.ProviderName, StringComparison.OrdinalIgnoreCase)
        || options.Router.Order?.Values.Any(l => l?.Contains(name, StringComparer.OrdinalIgnoreCase) == true) == true;

    /// <summary>
    /// The allowance a model of Antigravity draws from: its account has one for Gemini and another for Claude and GPT, and
    /// one that ran out says nothing about the other. Null when the family of the model is not known.
    /// </summary>
    private static string? AntigravityScope(AntigravityProfileOptions profile) =>
        !string.Equals(profile.QuotaSource, "antigravity", StringComparison.OrdinalIgnoreCase) ? null
        : (profile.ModelFamily ?? ModelFamilies.FromModel(profile.Model))?.ToLowerInvariant() switch
        {
            "google" => "gemini",
            "anthropic" => "claude",
            "openai" => "gpt",
            _ => null,
        };

    public static WorkerEntry Resolve(string name, CapatazOptions options)
    {
        var acp = options.AcpWorkers.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        var profile = options.Antigravity.Profiles
            .FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        var entry = Defaults.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? (profile is not null
                ? new WorkerEntry(name, profile.Description ?? "Antigravity profile.", WorkerBilling.Subscription,
                    Shell: true, Network: false, Models: [], Efforts: [],
                    CostRank: profile.CostRank ?? 50, QuotaSource: profile.QuotaSource, NeedsPlan: false, Direct: false,
                    CheapRepair: profile.CheapRepair ?? false, AnswersInPlace: profile.AnswersInPlace ?? false,
                    QuotaScope: profile.QuotaScope ?? AntigravityScope(profile),
                    ModelFamily: profile.ModelFamily ?? ModelFamilies.FromModel(profile.Model),
                    MaxContextTokens: profile.MaxContextTokens,
                    Enabled: profile.Enabled, Mcp: McpSupport.TrustedOnly)
                : acp is not null
                ? new WorkerEntry(name, acp.Description ?? "ACP worker.", WorkerBilling.Subscription, Shell: true, Network: true,
                    Models: [], Efforts: [], CostRank: acp.CostRank, QuotaSource: null, NeedsPlan: false, Direct: false,
                    CheapRepair: acp.CheapRepair, AnswersInPlace: false, Enabled: acp.Enabled,
                    Mcp: McpSupport.TrustedOnly)
                : new WorkerEntry(name, "another worker.", WorkerBilling.Subscription, false, false, [], [], 50, null,
                    false, false, false, false, Mcp: McpSupport.TrustedOnly));
        if (string.Equals(entry.Name, AnthropicOptions.ProviderName, StringComparison.OrdinalIgnoreCase))
            entry = entry with { Enabled = options.Anthropic.Enabled, ModelFamily = ModelFamilies.FromModel(options.Anthropic.Model) ?? "anthropic" };
        if (string.Equals(entry.Name, CopilotWorker.WorkerName, StringComparison.OrdinalIgnoreCase))
            entry = entry with { ModelFamily = ModelFamilies.FromModel(options.Copilot.Model) };
        if (string.Equals(entry.Name, OpenCodeWorker.WorkerName, StringComparison.OrdinalIgnoreCase))
        {
            entry = entry with
            {
                Models = options.OpenCode.Models,
                ModelFamily = ModelFamilies.FromModel(options.OpenCode.Models.FirstOrDefault()),
                MaxContextTokens = options.OpenCode.MaxContextTokens,
                Enabled = options.OpenCode.Enabled,
            };
            if (options.OpenCode.Models.Count > 0
                && options.OpenCode.Models.All(Routing.UnifiedRouteSelector.IsFreeModel))
            {
                entry = entry with
                {
                    Billing = WorkerBilling.Free,
                    CostRank = 5,
                    // Only a list served by OpenRouter alone ends with its allowance: OpenCode Zen models have their own.
                    QuotaSource = options.OpenCode.Models.All(m => m.Trim().StartsWith("openrouter/", StringComparison.OrdinalIgnoreCase))
                        ? "openrouter" : "opencode",
                };
            }
        }
        if (string.Equals(entry.Name, FreeHttpWorker.WorkerName, StringComparison.OrdinalIgnoreCase))
        {
            entry = entry with
            {
                Models = options.FreeHttp.Models,
                ModelFamily = FreeHttpWorker.FamilyOf(options.FreeHttp.Models.FirstOrDefault()),
                MaxContextTokens = options.FreeHttp.MaxContextTokens,
                Enabled = options.FreeHttp.Enabled,
                // Only a list served by OpenRouter alone ends with its allowance.
                QuotaSource = options.FreeHttp.Models.Count > 0
                    && options.FreeHttp.Models.All(m => m.Trim().StartsWith("openrouter/", StringComparison.OrdinalIgnoreCase)) ? "openrouter" : null,
            };
        }
        if (string.Equals(entry.Name, "gemini", StringComparison.OrdinalIgnoreCase)
            && options.Gemini.FreeTierOnly)
        {
            entry = entry with
            {
                Billing = WorkerBilling.Free,
                CostRank = 5,
                QuotaSource = "gemini",
                Models = options.Gemini.FreeModels.Count > 0
                    ? options.Gemini.FreeModels.Where(m => !m.StartsWith("gemma", StringComparison.OrdinalIgnoreCase)).ToList()
                    : ["gemini-4-hydrogen", "gemini-3.5-flash-lite"],
            };
        }

        var o = options.Workers.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        if (o is null) return entry;

        return entry with
        {
            Description = o.Description ?? entry.Description,
            Billing = Enum.TryParse<WorkerBilling>(o.Billing, ignoreCase: true, out var billing) ? billing : entry.Billing,
            Shell = o.Shell ?? entry.Shell,
            Network = o.Network ?? entry.Network,
            Models = o.Models ?? entry.Models,
            Efforts = o.Efforts ?? entry.Efforts,
            CostRank = o.CostRank ?? entry.CostRank,
            QuotaSource = o.QuotaSource ?? entry.QuotaSource,
            QuotaScope = o.QuotaScope ?? entry.QuotaScope,
            NeedsPlan = o.NeedsPlan ?? entry.NeedsPlan,
            Direct = o.Direct ?? entry.Direct,
            CheapRepair = o.CheapRepair ?? entry.CheapRepair,
            AnswersInPlace = o.AnswersInPlace ?? entry.AnswersInPlace,
            ModelFamily = o.ModelFamily
                ?? (string.IsNullOrWhiteSpace(o.Command?.Model) ? null : ModelFamilies.FromModel(o.Command.Model))
                ?? entry.ModelFamily,
            MaxContextTokens = o.MaxContextTokens ?? entry.MaxContextTokens,
            Enabled = o.Enabled ?? entry.Enabled,
            SimpleOnly = o.SimpleOnly ?? entry.SimpleOnly,
        };
    }

    public static bool IsEnabled(string name, CapatazOptions options) => Resolve(name, options).Enabled;

    /// <summary>The built-in workers and the configured ones.</summary>
    public static IReadOnlyList<string> KnownNames(CapatazOptions options) =>
        Defaults.Select(d => d.Name)
            .Concat(options.AcpWorkers.Keys)
            .Concat(options.Workers.Keys)
            .Concat(options.Antigravity.Profiles.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}

/// <summary>
/// The registered workers and which of them can take a task now. The quota pace, an unknown quota and the budget never
/// leave the choice empty; a worker whose quota is really spent, that is not registered, has no executable or whose
/// account is empty is never eligible.
/// </summary>
public sealed class WorkerCatalog(
    WorkerRegistry registry,
    IOptions<CapatazOptions> options,
    IRouteSignals signals,
    IBudgetGuard budget,
    IWorkerHealth health,
    IWorkerBalance balance,
    Func<string, string?>? env = null) : IWorkerCatalog
{
    private readonly Func<string, string?> readEnv = env ?? Environment.GetEnvironmentVariable;

    public IReadOnlyList<WorkerEntry> All => ProviderRanking.Rank(
        registry.Names.Select(Get).Where(e => e.Enabled && WorkerDefaults.IsAutomatic(e.Name, options.Value)),
        new RankContext(PreferNonDirect: false, PlanSkipSignals: true, Order: options.Value.Router.OrderFor(null)));

    public IReadOnlyList<WorkerEntry> Named =>
        [.. All, .. registry.Names.Select(Get).Where(e => e.Enabled && !WorkerDefaults.IsAutomatic(e.Name, options.Value))];

    /// <summary>A worker the privacy level of the current repository refuses counts as disabled.</summary>
    public WorkerEntry Get(string name)
    {
        var entry = WorkerDefaults.Resolve(name, options.Value);
        return entry.Enabled && DataScope.Refusal(name) is not null ? entry with { Enabled = false } : entry;
    }

    public async Task<Eligibility> EligibleAsync(IReadOnlyList<string> candidates, bool forceClaude, CancellationToken ct, int? promptTokens = null)
    {
        // Signals, budget and the balance checks are independent reads: they run together, and the results are
        // consumed below in the candidates' order.
        var readTask = ReadSignalsAsync(ct);
        var statusTask = budget is null ? Task.FromResult<BudgetStatus?>(null) : ReadBudgetAsync(ct);

        var eligible = new List<WorkerEntry>();
        var limited = new List<WorkerEntry>();
        var excluded = new List<WorkerExclusion>();

        // In candidate order: an exclusion already decided, or a worker waiting for its balance check.
        var steps = new List<(WorkerExclusion? Excluded, WorkerEntry? Entry, string? WorkerName, Task<BalanceState>? Balance)>();

        foreach (var name in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var worker = registry.Find(name);
            if (worker is null)
            {
                steps.Add((new WorkerExclusion(name, WorkerExclusions.NotRegistered), null, null, null));
                continue;
            }

            if (DataScope.Refusal(worker.Name) is not null)
            {
                steps.Add((new WorkerExclusion(worker.Name, WorkerExclusions.Privacy), null, null, null));
                continue;
            }

            var entry = Get(worker.Name);
            if (!entry.Enabled)
            {
                steps.Add((new WorkerExclusion(entry.Name, WorkerExclusions.Disabled), null, null, null));
                continue;
            }

            if (string.Equals(entry.Name, "gemini", StringComparison.OrdinalIgnoreCase)
                && (!options.Value.Gemini.Enabled || string.IsNullOrWhiteSpace(readEnv(options.Value.Gemini.ApiKeyVariable))))
            {
                steps.Add((new WorkerExclusion(entry.Name, WorkerExclusions.Disabled), null, null, null));
                continue;
            }

            if (string.Equals(entry.Name, AnthropicOptions.ProviderName, StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(readEnv(options.Value.Anthropic.ApiKeyVariable)))
            {
                steps.Add((new WorkerExclusion(entry.Name, WorkerExclusions.Disabled), null, null, null));
                continue;
            }

            // Only the models of OpenRouter need this key; with none but them and no key, every run fails.
            if (string.Equals(entry.Name, OpenCodeWorker.WorkerName, StringComparison.OrdinalIgnoreCase)
                && (!options.Value.OpenCode.Enabled || (string.IsNullOrWhiteSpace(readEnv("OPENROUTER_API_KEY"))
                    && OpenCodeWorker.NeedsOpenRouterKey(options.Value.OpenCode.Models))))
            {
                steps.Add((new WorkerExclusion(entry.Name, WorkerExclusions.Disabled), null, null, null));
                continue;
            }

            if (string.Equals(entry.Name, FreeHttpWorker.WorkerName, StringComparison.OrdinalIgnoreCase)
                && FreeHttpWorker.Routes(options.Value, readEnv).Count == 0)
            {
                steps.Add((new WorkerExclusion(entry.Name, WorkerExclusions.Disabled), null, null, null));
                continue;
            }

            if (worker is IExecutableWorker cli && ExecutableResolver.Resolve(cli.Executable) is null)
            {
                steps.Add((new WorkerExclusion(worker.Name, WorkerExclusions.NoExecutable), null, null, null));
                continue;
            }

            steps.Add((null, entry, worker.Name, balance is null ? null : balance.CheckAsync(worker.Name, ct)));
        }

        var read = await readTask.ConfigureAwait(false);
        var status = await statusTask.ConfigureAwait(false);
        await Task.WhenAll(steps.Where(s => s.Balance is not null).Select(s => s.Balance!)).ConfigureAwait(false);

        foreach (var (exclusion, pending, workerName, balanceTask) in steps)
        {
            if (exclusion is not null)
            {
                excluded.Add(exclusion);
                continue;
            }

            var entry = pending!;
            if (balanceTask is not null && await balanceTask.ConfigureAwait(false) == BalanceState.Empty)
            {
                excluded.Add(new WorkerExclusion(workerName!, WorkerExclusions.NoBalance));
                continue;
            }

            var reason = Limit(entry, read, status, forceClaude);
            if (reason is null)
            {
                eligible.Add(entry);
                continue;
            }

            // An open circuit and a spent quota are never brought back: the worker is known to fail.
            if (WorkerExclusions.CanComeBack(reason))
                limited.Add(entry);
            excluded.Add(new WorkerExclusion(entry.Name, reason));
        }

        if (eligible.Count > 0 || limited.Count == 0)
            return FitContext(eligible, excluded, promptTokens);

        // Nothing would be left: the ones that may come back stay.
        excluded.RemoveAll(e => WorkerExclusions.CanComeBack(e.Reason));
        return FitContext(limited, excluded, promptTokens);
    }

    /// <summary>Drops the workers whose window cannot hold the prompt; the list is never emptied by this step.</summary>
    private Eligibility FitContext(IReadOnlyList<WorkerEntry> entries, List<WorkerExclusion> excluded, int? promptTokens)
    {
        var (fit, tooSmall) = ContextFit.Filter(entries, promptTokens, options.Value.ContextRouting);
        excluded.AddRange(tooSmall);
        return new Eligibility(fit, excluded);
    }

    /// <summary>The health, quota or budget reason that keeps the worker out; null when none does.</summary>
    private string? Limit(WorkerEntry entry, RouteSignals read, BudgetStatus? status, bool forceClaude)
    {
        var router = options.Value.Router;
        // The pace credit never lets a nearly empty window through: the real use decides here. It comes before the
        // circuit, which a spent quota also opens: a caller may bring an open circuit back, never a spent quota.
        if (entry.QuotaSource is { } spent && router.MinRemainingPercent > 0
            && (UsedOf(read.Quotas, entry.Name) ?? UsedOf(read.Quotas, spent)) >= 100 - router.MinRemainingPercent)
            return WorkerExclusions.QuotaExhausted;

        if (health is not null && !health.TryAcquire(entry.Name))
            return WorkerExclusions.CircuitOpen;

        if (entry.QuotaSource is { } source
            && (QuotaOf(read.Quotas, entry.Name) ?? QuotaOf(read.Quotas, source)) >= router.AvoidAtPercent)
            return WorkerExclusions.Quota;
        if (read.UnknownQuota?.Contains(entry.Name, StringComparer.OrdinalIgnoreCase) == true)
            return WorkerExclusions.QuotaUnknown;

        if (status is null)
            return null;
        if (entry.Billing == WorkerBilling.Money && status.MoneyBlocked)
            return WorkerExclusions.Budget;

        var claude = entry.Direct || string.Equals(entry.Name, "claude", StringComparison.OrdinalIgnoreCase);
        return claude && status.ClaudeBlocked && !forceClaude ? WorkerExclusions.Budget : null;
    }

    /// <summary>Highest usage reported under the name; null without a signal.</summary>
    private static double? QuotaOf(IReadOnlyList<QuotaSignal> quotas, string name) => quotas
        .Where(q => string.Equals(q.Worker, name, StringComparison.OrdinalIgnoreCase))
        .Max(q => (double?)q.PacedPercent);

    /// <summary>Highest real (not paced) usage reported under the name; null without a signal.</summary>
    private static double? UsedOf(IReadOnlyList<QuotaSignal> quotas, string name) => quotas
        .Where(q => string.Equals(q.Worker, name, StringComparison.OrdinalIgnoreCase))
        .Max(q => (double?)q.UsedPercent);

    private async Task<BudgetStatus?> ReadBudgetAsync(CancellationToken ct) =>
        await budget.GetStatusAsync(null, ct).ConfigureAwait(false);

    /// <summary>Quotas do not depend on a repository; failing to read them excludes nobody.</summary>
    private async Task<RouteSignals> ReadSignalsAsync(CancellationToken ct)
    {
        if (signals is null)
            return RouteSignals.Empty;
        try
        {
            return await signals.GetAsync("", ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return RouteSignals.Empty;
        }
    }
}
