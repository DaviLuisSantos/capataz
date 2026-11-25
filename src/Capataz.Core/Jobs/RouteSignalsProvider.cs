using Capataz.Core.Budget;

namespace Capataz.Core.Jobs;

/// <summary>
/// Joins the last known subscription usage of Claude and Codex with the workers' history. It never waits for a usage
/// reading, and a failing source leaves out only its own signals.
/// </summary>
public sealed class RouteSignalsProvider(IUsageSource claude, IUsageSource codex, IWorkerHistory history) : IRouteSignals
{
    public async Task<RouteSignals> GetAsync(string repoPath, CancellationToken ct)
    {
        var quotas = new List<QuotaSignal>(2);
        // A Claude limit restricted to one model (with a scope) does not exhaust the worker; Codex has no scopes.
        Add(quotas, "claude", claude, w => w.Kind);
        Add(quotas, "codex", codex, w => w.ResetsText ?? w.Kind);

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

    /// <summary>Adds the most used window without a scope, when the source has one.</summary>
    private static void Add(List<QuotaSignal> quotas, string worker, IUsageSource source, Func<ClaudeUsageWindow, string> name)
    {
        try
        {
            if (source.Peek()?.Windows.Where(w => w.Scope is null).MaxBy(w => w.UsedPercent) is { } window)
                quotas.Add(new QuotaSignal(worker, window.UsedPercent, name(window), window.ResetsAt));
        }
        catch (Exception)
        {
            // No reading, no signal.
        }
    }
}
