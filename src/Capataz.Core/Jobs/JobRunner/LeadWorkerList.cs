using System.Text;
using Capataz.Core.Events;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Chooses which workers the lead may use, and describes their quota and history to it.</summary>
internal sealed class LeadWorkerList(IRouteSignals? signals, IWorkerCatalog? catalog, IOptions<CapatazOptions> options, ILogger logger)
{
    /// <summary>
    /// The workers offered to the lead, with their quota and history. One that cannot run is left out. When Capataz chose
    /// them (the request named none), so is one that is not eligible or is close to its quota, and the routed one is
    /// listed first. None of these filters leaves the list empty.
    /// </summary>
    internal async Task<(IReadOnlyList<string> Workers, string? Signals)> LeadWorkersAsync(JobCreated job, CancellationToken ct)
    {
        var current = RouteSignals.Empty;
        try
        {
            if (signals is not null)
                current = await signals.GetAsync(job.RepoPath, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read the worker signals of {Repo}", job.RepoPath);
        }

        var router = options.Value.Router;
        var auto = job.Decision?.AutoWorkers == true;
        var workers = await EligibleWorkersAsync(job, auto, ct).ConfigureAwait(false);
        if (auto)
        {
            var within = workers.Where(w => !current.Quotas.Any(q =>
                string.Equals(q.Worker, w, StringComparison.OrdinalIgnoreCase) && q.PacedPercent >= router.EffectiveWarnAtPercent)).ToList();
            if (within.Count > 0)
                workers = within;
            if (catalog is not null)
            {
                var freeOnly = workers.Where(w => catalog.Get(w).Billing == WorkerBilling.Free).ToList();
                if (freeOnly.Count > 0)
                    workers = freeOnly;
            }
            workers = [.. workers.OrderBy(w => string.Equals(w, job.Decision!.Worker, StringComparison.OrdinalIgnoreCase) ? 0 : 1)];
        }

        var text = new StringBuilder();
        ClaudeRouter.AppendSignals(text, workers, auto, current, router.EffectiveWarnAtPercent);
        return (workers, text.Length == 0 ? null : text.ToString().Trim());
    }

    /// <summary>
    /// The job's workers the catalog accepts: quota and budget only remove one Capataz chose. When none would be left,
    /// the ones Capataz chose that can run and still have quota, else all; all too when the eligibility cannot be read.
    /// </summary>
    private async Task<IReadOnlyList<string>> EligibleWorkersAsync(JobCreated job, bool auto, CancellationToken ct)
    {
        if (catalog is null)
            return job.AllowedWorkers;
        try
        {
            var eligibility = await catalog.EligibleAsync(job.AllowedWorkers, job.ForceClaude, ct, job.PromptTokens).ConfigureAwait(false);
            var (eligible, excluded) = eligibility;
            var usable = job.AllowedWorkers.Where(w => auto
                ? eligible.Any(e => string.Equals(e.Name, w, StringComparison.OrdinalIgnoreCase))
                : !excluded.Any(x => string.Equals(x.Name, w, StringComparison.OrdinalIgnoreCase)
                    && WorkerExclusions.CannotRun(x.Reason))).ToList();
            return usable.Count > 0 ? usable : auto ? eligibility.Fallback(job.AllowedWorkers) : job.AllowedWorkers;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not check which workers are eligible for {Repo}", job.RepoPath);
            return job.AllowedWorkers;
        }
    }
}
