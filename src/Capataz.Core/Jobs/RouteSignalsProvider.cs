using Capataz.Core.Budget;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>
/// Joins the last known subscription usage (by each worker's quota source) with the workers' history. It never waits
/// for a usage reading, and a failing source leaves out only its own signals.
/// </summary>
public sealed class RouteSignalsProvider(
    IReadOnlyDictionary<string, IUsageSource> sources, IWorkerHistory history, CapatazOptions options,
    QuotaLog? quotaLog = null) : IRouteSignals
{
    private const string ClaudeSource = "claude";

    public RouteSignalsProvider(IUsageSource claude, IUsageSource codex, IWorkerHistory history)
        : this(new Dictionary<string, IUsageSource> { [ClaudeSource] = claude, ["codex"] = codex }, history, new CapatazOptions())
    {
    }

    public async Task<RouteSignals> GetAsync(string repoPath, CancellationToken ct)
    {
        var workers = WorkerDefaults.KnownNames(options).Select(n => WorkerDefaults.Resolve(n, options)).ToList();
        var quotas = new List<QuotaSignal>(workers.Count);
        foreach (var (sourceName, source) in sources)
        {
            // A Claude limit restricted to one model (with a scope) does not exhaust the worker; Codex has no scopes.
            Func<ClaudeUsageWindow, string> name = string.Equals(sourceName, ClaudeSource, StringComparison.OrdinalIgnoreCase)
                ? w => w.Kind
                : w => w.Scope is { Length: > 0 } s ? $"{s} ({w.Kind})" : w.ResetsText ?? w.Kind;
            var users = workers.Where(w => string.Equals(w.QuotaSource, sourceName, StringComparison.OrdinalIgnoreCase));
            foreach (var worker in users)
                Add(quotas, worker.Name, worker.QuotaScope, source, name);
            if (quotaLog is not null)
                await quotaLog.RecordAsync(sourceName, PeekOrNull(source), ct).ConfigureAwait(false);
        }

        IReadOnlyList<HistorySignal> runs = [];
        try
        {
            runs = await history.GetAsync(repoPath, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // The quotas are still worth showing.
        }

        return new RouteSignals(quotas, runs);
    }

    private static ClaudeUsageStatus? PeekOrNull(IUsageSource source)
    {
        try { return source.Peek(); } catch (Exception) { return null; }
    }

    /// <summary>Adds the most used window matching <paramref name="scope"/>, or unscoped when omitted.</summary>
    private static void Add(
        List<QuotaSignal> quotas, string worker, string? scope, IUsageSource source, Func<ClaudeUsageWindow, string> name)
    {
        try
        {
            var all = source.Peek()?.Windows;
            if (all is null || all.Count == 0)
                return;
            ClaudeUsageWindow? window = null;
            if (!string.IsNullOrWhiteSpace(scope))
            {
                var wanted = scope.Trim();
                window = all.Where(w => w.Scope is { } s
                    && (string.Equals(s, wanted, StringComparison.OrdinalIgnoreCase)
                        || s.Contains(wanted, StringComparison.OrdinalIgnoreCase)))
                    .MaxBy(w => w.UsedPercent);
            }
            window ??= all.Where(w => w.Scope is null).MaxBy(w => w.UsedPercent)
                ?? (string.IsNullOrWhiteSpace(scope) ? all.MaxBy(w => w.UsedPercent) : null);
            if (window is not null)
                quotas.Add(new QuotaSignal(worker, window.UsedPercent, name(window), window.ResetsAt));
        }
        catch (Exception)
        {
            // No reading, no signal.
        }
    }
}
