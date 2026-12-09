using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>Whether a worker's context window holds a job's prompt with room left for the answer.</summary>
public static class ContextFit
{
    /// <summary>Window needed: ceil(tokens * SafetyFactor) + ReserveTokens.</summary>
    public static int Required(int promptTokens, ContextRoutingOptions o)
    {
        var scaled = Math.Ceiling(promptTokens * o.SafetyFactor) + o.ReserveTokens;
        return scaled >= int.MaxValue ? int.MaxValue : (int)scaled;
    }

    /// <summary>True when routing is off, the size is unknown or the worker declares no window.</summary>
    public static bool Fits(WorkerEntry e, int? promptTokens, ContextRoutingOptions o)
    {
        if (!o.Enabled || promptTokens is not { } tokens || e.MaxContextTokens is not { } window)
            return true;
        return window >= Required(tokens, o);
    }

    /// <summary>Never returns an empty fit list: when none fits, the entry with the largest window stays.</summary>
    public static (IReadOnlyList<WorkerEntry> Fit, IReadOnlyList<WorkerExclusion> Excluded) Filter(
        IReadOnlyList<WorkerEntry> entries, int? promptTokens, ContextRoutingOptions o)
    {
        if (entries.Count == 0 || !o.Enabled || promptTokens is null)
            return (entries, []);

        var fit = entries.Where(e => Fits(e, promptTokens, o)).ToList();
        if (fit.Count == 0)
        {
            var biggest = entries
                .OrderByDescending(e => e.MaxContextTokens ?? int.MaxValue)
                .ThenBy(e => e.CostRank)
                .First();
            fit.Add(biggest);
        }

        var excluded = entries
            .Where(e => !fit.Contains(e))
            .Select(e => new WorkerExclusion(e.Name, WorkerExclusions.ContextTooSmall))
            .ToList();
        // Keep the caller's order.
        return (entries.Where(fit.Contains).ToList(), excluded);
    }
}
