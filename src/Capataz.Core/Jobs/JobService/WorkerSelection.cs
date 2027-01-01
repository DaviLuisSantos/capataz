using System.Globalization;
using Capataz.Core.Approvals;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Privacy;
using Capataz.Core.Projects;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Which workers a job may use: the defaults, the eligibility, the advice and the bandit.</summary>
internal sealed class WorkerSelection(
    WorkerRegistry workers,
    IWorkerCatalog catalog,
    IOptions<CapatazOptions> options,
    IRouteSignals signals,
    BanditAdvisor bandit,
    TimeProvider time)
{
    /// <summary>The planned workers when the catalog has none that may be part of a plan.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedWorkers = ["dsh", "codex"];

    /// <summary>
    /// What a planned job gets when the request names no worker: every registered worker that may be part of a plan,
    /// the cheapest first.
    /// </summary>
    public IReadOnlyList<string> DefaultWorkers =>
        First(catalog.All.Where(e => !e.Direct)).Select(e => e.Name).ToList() is { Count: > 0 } names ? names : FallbackWorkers;

    /// <summary>Without the workers kept for complex tasks, which are never a first choice; all of them when only those exist.</summary>
    internal IReadOnlyList<WorkerEntry> First(IEnumerable<WorkerEntry> entries)
    {
        var all = entries.ToList();
        var first = options is null ? all : all.Where(e => !ReservedWorkers.IsListed(e.Name, options.Value)).ToList();
        return first.Count > 0 ? first : all;
    }

    internal IReadOnlyList<string> FallbackWorkers =>
        options?.Value is { } o && Profiles.IsSingleProvider(o, out var single) && single is not null ? [single] : DefaultAllowedWorkers;

    /// <summary>
    /// The eligibility of <paramref name="names"/> taken from one reading over every considered worker, as
    /// <see cref="IWorkerCatalog.EligibleAsync"/> would give it for these names alone: when none is left, the limited
    /// ones stay (one without quota only when the request <paramref name="named"/> it); then the workers whose window
    /// cannot hold <paramref name="promptTokens"/> are dropped.
    /// </summary>
    internal async Task<Eligibility> NarrowAsync(
        Lazy<Task<Eligibility>> everyone, IReadOnlyList<string> names, int? promptTokens, CapatazOptions settings,
        bool named = false)
    {
        var all = await everyone.Value.ConfigureAwait(false);
        var eligible = new List<WorkerEntry>();
        var limited = new List<WorkerEntry>();
        var excluded = new List<WorkerExclusion>();
        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (all.Eligible.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)) is { } entry)
                eligible.Add(entry);
            else if (all.Excluded.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)) is { } exclusion)
            {
                excluded.Add(exclusion);
                if (IsLimit(exclusion.Reason))
                    limited.Add(catalog.Get(exclusion.Name));
            }
            else
                excluded.Add(new WorkerExclusion(name, WorkerExclusions.NotRegistered));
        }

        if (eligible.Count == 0 && limited.Count > 0)
        {
            // Nothing would be left: the limited ones stay, as the catalog does.
            excluded.RemoveAll(x => IsLimit(x.Reason));
            eligible = limited;
        }
        var (fit, tooSmall) = ContextFit.Filter(eligible, promptTokens, settings.ContextRouting);
        excluded.AddRange(tooSmall);
        return new Eligibility(fit, excluded);

        bool IsLimit(string reason) =>
            WorkerExclusions.CanComeBack(reason)
            || (named && reason == WorkerExclusions.QuotaExhausted);
    }

    /// <summary>Nobody can be used, and at least one worker is out because its quota is spent.</summary>
    internal static bool OutOfQuota(Eligibility? eligibility) =>
        eligibility is { Eligible.Count: 0 } && eligibility.Excluded.Any(x => x.Reason == WorkerExclusions.QuotaExhausted);

    /// <summary>
    /// The workers left out as the decision records them, with the usage and the reset of those out for their quota.
    /// Those that are not registered or are disabled were never a choice.
    /// </summary>
    internal async Task<IReadOnlyList<ExcludedWorker>> DescribeAsync(
        IReadOnlyList<WorkerExclusion> excluded, RouteSignals read, string repoPath, CancellationToken ct)
    {
        var left = excluded.Where(x => x.Reason is not (WorkerExclusions.NotRegistered or WorkerExclusions.Disabled)).ToList();
        // The signals are only read beforehand for the advice.
        if (read.Quotas.Count == 0 && left.Any(x => WorkerExclusions.IsQuota(x.Reason)))
            read = await ReadSignalsAsync(repoPath, ct).ConfigureAwait(false);
        return [.. left.Select(x =>
        {
            var quota = !WorkerExclusions.IsQuota(x.Reason) ? null
                : MostUsed(x.Name) ?? (catalog.Get(x.Name).QuotaSource is { } source ? MostUsed(source) : null);
            return new ExcludedWorker(x.Name, x.Reason, quota?.UsedPercent, quota?.ResetsAt);
        })];

        QuotaSignal? MostUsed(string name) => read.Quotas
            .Where(q => string.Equals(q.Worker, name, StringComparison.OrdinalIgnoreCase)).MaxBy(q => q.UsedPercent);
    }

    /// <summary>Throws when the privacy level of the repository allows none of the registered workers, with the reason of each.</summary>
    internal void RequireAllowed()
    {
        var known = workers.Names.Where(n => WorkerDefaults.IsAutomatic(n, options.Value) && WorkerDefaults.IsEnabled(n, options.Value)).ToList();
        var refusals = known.Select(n => DataScope.Refusal(n)).OfType<string>().ToList();
        if (known.Count > 0 && refusals.Count == known.Count)
            throw new JobValidationException(new Dictionary<string, string[]>
            {
                ["workers"] = ["Nenhum worker pode receber o conteúdo deste repositório. " + string.Join(" ", refusals)],
            });
    }

    /// <summary>The error of a job that no worker can take for lack of quota: who is out, why and until when.</summary>
    internal async Task<JobValidationException> NoQuotaAsync(
        IReadOnlyList<WorkerExclusion> excluded, RouteSignals read, string repoPath, CancellationToken ct)
    {
        var clock = time ?? TimeProvider.System;
        var now = clock.GetUtcNow();
        string At(DateTimeOffset at) =>
            TimeZoneInfo.ConvertTime(at, clock.LocalTimeZone).ToString("dd/MM HH:mm", CultureInfo.InvariantCulture);

        var left = await DescribeAsync(excluded, read, repoPath, ct).ConfigureAwait(false);
        var listed = left.Select(w =>
        {
            string?[] details =
            [
                w.UsedPercent is { } used ? string.Create(CultureInfo.InvariantCulture, $"{used:0.#}% usado") : null,
                w.ResetsAt is { } at && at > now ? $"renova em {At(at)}" : null,
            ];
            var known = string.Join(", ", details.Where(d => d is not null));
            return $"{w.Worker}: {ReasonText(w.Reason)}{(known.Length > 0 ? $" ({known})" : "")}";
        });
        var next = left.Where(w => w.ResetsAt > now).Min(w => w.ResetsAt);
        var message = $"Nenhum worker com cota disponível para este job. {string.Join("; ", listed)}."
            + (next is { } reset ? $" Próxima renovação: {At(reset)}." : "");
        return new JobValidationException(new Dictionary<string, string[]> { ["workers"] = [message] });
    }

    internal static string ReasonText(string reason) => reason switch
    {
        WorkerExclusions.QuotaExhausted => "cota esgotada",
        WorkerExclusions.Quota => "cota perto do limite",
        WorkerExclusions.QuotaUnknown => "cota desconhecida",
        WorkerExclusions.Budget => "orçamento esgotado",
        WorkerExclusions.CircuitOpen => "em pausa após falhas",
        WorkerExclusions.ContextTooSmall => "contexto pequeno demais para o pedido",
        WorkerExclusions.NoBalance => "conta sem saldo",
        WorkerExclusions.NoExecutable => "executável não encontrado",
        WorkerExclusions.Privacy => "não pode receber este repositório",
        _ => reason,
    };

    /// <summary>
    /// The names of <paramref name="names"/> whose context window holds the prompt. Never empty when
    /// <paramref name="names"/> is not: with none that fits, the one with the largest window stays.
    /// </summary>
    internal IReadOnlyList<string> FitNames(IReadOnlyList<string> names, int? promptTokens, CapatazOptions settings) =>
        [.. ContextFit.Filter([.. names.Select(catalog.Get)], promptTokens, settings.ContextRouting).Fit.Select(e => e.Name)];

    /// <summary>
    /// <paramref name="decision"/> with the bandit's trace and, when <paramref name="apply"/>, with the worker and model
    /// of its arm. A failure of the bandit never stops the job: the decision stays as it was.
    /// </summary>
    internal async Task<RouteDecision> WithBanditAsync(
        RouteDecision decision, IReadOnlyList<string> names, RouteSignals read, string repoPath, string prompt,
        bool apply, int? promptTokens, Func<IReadOnlyList<string>, int?, Task<Eligibility>> eligibility, CancellationToken ct)
    {
        if (bandit is null)
            return decision;
        try
        {
            var (eligible, _) = await eligibility(names, promptTokens).ConfigureAwait(false);
            var trace = await bandit.SuggestAsync(
                eligible, read, ArmStatistics.RepoKey(repoPath), decision.Question ? "question" : "change", prompt.Length,
                apply, Random.Shared, ct, prompt).ConfigureAwait(false);
            if (trace is null || !apply)
                return decision with { Bandit = trace };

            // Arm ids are lower case: the names come back as the catalog writes them.
            var (name, model) = ArmIds.Parse(trace.SuggestedArm);
            var entry = eligible.First(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
            var same = string.Equals(entry.Name, decision.Worker, StringComparison.OrdinalIgnoreCase);
            return decision with
            {
                Worker = entry.Name,
                Model = entry.Models.FirstOrDefault(m => string.Equals(m, model, StringComparison.OrdinalIgnoreCase)),
                // Another worker keeps the effort only if it has it.
                Effort = same ? decision.Effort
                    : entry.Efforts.FirstOrDefault(e => string.Equals(e, decision.Effort, StringComparison.OrdinalIgnoreCase)),
                Bandit = trace,
            };
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return decision;
        }
    }

    /// <summary>The signals only help the advice: failing to read them never stops the job.</summary>
    internal async Task<RouteSignals> ReadSignalsAsync(string repoPath, CancellationToken ct)
    {
        if (signals is null)
            return RouteSignals.Empty;
        try
        {
            return await signals.GetAsync(repoPath, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return RouteSignals.Empty;
        }
    }

    /// <summary>
    /// The advice over the workers of <paramref name="names"/> that can be chosen, filtered as the router does: quota
    /// and budget only remove one when Capataz chose the workers. All of them when the eligibility cannot be read.
    /// </summary>
    internal async Task<(AdvisorSuggestion Suggestion, IReadOnlyList<WorkerEntry> Usable)> SuggestAsync(
        AdvisorInput input, IReadOnlyList<string> names, bool autoWorkers, double warnAtPercent, int? promptTokens,
        Func<IReadOnlyList<string>, int?, Task<Eligibility>> eligibility, CancellationToken ct)
    {
        IReadOnlyList<WorkerEntry> usable;
        try
        {
            var (eligible, excluded) = await eligibility(names, promptTokens).ConfigureAwait(false);
            usable = autoWorkers
                ? eligible
                : names.Where(name => !excluded.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)
                        && WorkerExclusions.CannotRun(x.Reason)))
                    .Select(catalog.Get).ToList();
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            usable = names.Select(catalog.Get).ToList();
        }
        return (RuleAdvisor.Suggest(input with { Eligible = usable }, warnAtPercent), usable);
    }

    /// <summary>
    /// The routing decision made from the advice. Without a suggested worker (none that is not direct can be chosen)
    /// the first usable candidate takes the job.
    /// </summary>
    internal RouteDecision AdvisedRoute(
        AdvisorSuggestion advice, IReadOnlyList<WorkerEntry> usable, IReadOnlyList<string> candidates, bool autoWorkers,
        RouterOptions routing, PlanSignals? skipSignals, Random? planTrial)
    {
        var worker = advice.Worker.Length > 0 ? advice.Worker
            : usable.Count > 0 ? usable[0].Name
            : candidates.Count > 0 ? candidates[0]
            : FallbackWorkers[0];
        var entry = catalog.Get(worker);
        var question = advice.Exit == "answer";
        var decision = new RouteDecision(question, worker, null, advice.Effort,
            advice.Exit == "plan" && !entry.Direct, RouteReasons.Advisor, RouteReasons.Advisor, autoWorkers);
        // The same rule as for a routed change: a cheap worker always gets a plan.
        return ClaudeRouter.WithPlanForCheapWorker(decision, routing, entry, planTrial, skipSignals);
    }

    /// <summary>The registered names of <paramref name="names"/>, without repeats; the first unknown one is an error.</summary>
    internal List<string> ResolveWorkers(IReadOnlyList<string> names, Action<string, string> error)
    {
        var resolved = new List<string>();
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name) || workers.Find(name.Trim()) is not { } worker)
            {
                error("allowedWorkers", $"Unknown worker '{name}'. Available: {string.Join(", ", workers.Names.Order())}.");
                break;
            }
            if (DataScope.Refusal(worker.Name) is { } refusal)
            {
                error("allowedWorkers", refusal);
                break;
            }
            if (!catalog.Get(worker.Name).Enabled)
            {
                error("allowedWorkers", $"Worker '{worker.Name}' is disabled.");
                break;
            }
            if (!resolved.Contains(worker.Name))
                resolved.Add(worker.Name);
        }
        return resolved;
    }
}
