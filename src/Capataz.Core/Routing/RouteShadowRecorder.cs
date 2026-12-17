using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Routing;

public sealed class EventStoreRouteShadowSink(
    IEventStore store,
    ILogger<EventStoreRouteShadowSink> logger) : IRouteShadowSink
{
    public const string StreamId = "routing-shadow";
    public const string EventType = "RouteShadowComparison";

    public async Task RecordAsync(RouteShadowComparison comparison, CancellationToken ct)
    {
        if (comparison.JobId is { Length: > 0 } jobId)
            await store.AppendAsync(jobId, EventType, comparison, new EventScope(jobId, comparison.SubtaskId), ct).ConfigureAwait(false);
        else
            await store.AppendAsync(StreamId, EventType, comparison, ct).ConfigureAwait(false);
        logger?.LogDebug("Route shadow recorded for {Action} (diverged={Diverged})", comparison.Action, comparison.Diverged);
    }
}

public static class RouteShadow
{
    public static RouteShadowComparison Compare(RouteSelectionRequest req, RouteSelectionResult result, string? jobId, string? subtaskId,
        string legacyWorker, string? legacyModel, string? legacyEffort, bool applied)
    {
        var sel = result.Selected;
        var diverged = sel is null
            || !string.Equals(sel.Provider, legacyWorker, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(sel.Model, legacyModel, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(sel.Effort, legacyEffort, StringComparison.OrdinalIgnoreCase);
        var top = result.Ranked.Take(3)
            .Select(r => new RouteCandidateScore(r.Candidate.Provider, r.Candidate.Model, r.Candidate.Effort, r.TotalScore, r.Propensity, r.ShadowPrice))
            .ToList();
        var shadow = result.Ranked.FirstOrDefault(r => sel is not null && ReferenceEquals(r.Candidate, sel))?.ShadowPrice
            ?? result.Ranked.FirstOrDefault()?.ShadowPrice;
        return new RouteShadowComparison(req.Action.ToString(), jobId, subtaskId, req.Attempt,
            legacyWorker, legacyModel, legacyEffort, sel?.Provider, sel?.Model, sel?.Effort,
            diverged, applied, result.BlockReason, sel is null ? null : shadow, top,
            [.. result.Excluded.Select(e => $"{e.Name}: {e.Reason}")]);
    }

    public static async Task<RouteSelectionResult?> TryRecordAsync(IRouteSelector? selector, IRouteShadowSink? sink, RouteSelectionRequest req,
        string? jobId, string? subtaskId, string legacyWorker, string? legacyModel, string? legacyEffort, bool applied, CancellationToken ct)
    {
        if (selector is null) return null;
        try
        {
            var result = await selector.SelectAsync(req, ct).ConfigureAwait(false);
            if (sink is not null)
                await sink.RecordAsync(Compare(req, result, jobId, subtaskId, legacyWorker, legacyModel, legacyEffort, applied), ct)
                    .ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance.LogWarning(ex, "Route shadow comparison failed");
            return null;
        }
    }
}
