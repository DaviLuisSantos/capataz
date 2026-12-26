using System.Collections.Concurrent;
using Capataz.Core.Budget;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Jobs;

/// <summary>
/// Joins the last known subscription usage (by each worker's quota source) with the workers' history. It waits only
/// for a missing or old reading of Claude's source or of one that a worker with a quota scope depends on; when that
/// fails, the scoped workers are listed in <see cref="RouteSignals.UnknownQuota"/>. A failing source leaves out only its own signals.
/// </summary>
public sealed class RouteSignalsProvider(
    IReadOnlyDictionary<string, IUsageSource> sources,
    IWorkerHistory history,
    CapatazOptions options,
    TimeProvider time,
    IQuotaReservations reservations,
    ILogger<RouteSignalsProvider> logger,
    IFreeQuotaTracker freeQuota,
    QuotaLog? quotaLog = null) : IRouteSignals
{
    private readonly ConcurrentDictionary<string, byte> _warned = new();

    private const string ClaudeSource = "claude";

    public async Task<RouteSignals> GetAsync(string repoPath, CancellationToken ct)
    {
        var workers = WorkerDefaults.KnownNames(options).Select(n => WorkerDefaults.Resolve(n, options)).ToList();
        var quotas = new List<QuotaSignal>(workers.Count);
        var unknown = new List<string>();
        // The history and every source are read together; each source fills its own lists, joined below in source order.
        var historyTask = ReadHistoryAsync(repoPath, ct);
        var perSource = await Task.WhenAll(sources.Select(s => ReadSourceAsync(s.Key, s.Value, workers, ct))).ConfigureAwait(false);
        foreach (var (sourceQuotas, sourceUnknown) in perSource)
        {
            quotas.AddRange(sourceQuotas);
            unknown.AddRange(sourceUnknown);
        }

        var runs = await historyTask.ConfigureAwait(false);

        if (freeQuota is not null)
        {
            foreach (var provider in new[] { "openrouter", "gemini", "opencode" })
            {
                try
                {
                    var snap = freeQuota.GetSnapshot(provider);
                    var used = snap.DailyExhausted || AllFreeModelsBlocked(freeQuota, provider) ? 100.0 : snap.UsedPercent;
                    quotas.Add(new QuotaSignal(snap.Provider, used, "24h", snap.ResetsAt, Paced: used, UnderPace: false));
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // No free-quota reading, no signal.
                }
            }
        }

        return new RouteSignals(quotas, runs, unknown);
    }

    private async Task<IReadOnlyList<HistorySignal>> ReadHistoryAsync(string repoPath, CancellationToken ct)
    {
        try
        {
            return await history.GetAsync(repoPath, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // The quotas are still worth showing.
            return [];
        }
    }

    private async Task<(List<QuotaSignal> Quotas, List<string> Unknown)> ReadSourceAsync(
        string sourceName, IUsageSource source, List<WorkerEntry> workers, CancellationToken ct)
    {
        var quotas = new List<QuotaSignal>();
        var unknown = new List<string>();
        {
            // A Claude limit restricted to one model (with a scope) does not exhaust the worker; Codex has no scopes.
            Func<ClaudeUsageWindow, string> name = string.Equals(sourceName, ClaudeSource, StringComparison.OrdinalIgnoreCase)
                ? w => w.Kind
                : w => w.Scope is { Length: > 0 } s ? $"{s} ({w.Kind})" : w.ResetsText ?? w.Kind;
            var users = workers.Where(w => string.Equals(w.QuotaSource, sourceName, StringComparison.OrdinalIgnoreCase));
            // The share of the windows held by runs in flight always counts in the usage, fitted token weights or not.
            var held = reservations is not null
                ? QuotaScopes.HeldQuota(reservations, options, sourceName)
                : null;
            var scoped = users.Where(w => w.Enabled && !string.IsNullOrWhiteSpace(w.QuotaScope)).ToList();
            var isClaude = string.Equals(sourceName, ClaudeSource, StringComparison.OrdinalIgnoreCase);
            if (scoped.Count > 0 || (isClaude && users.Any(w => w.Enabled)))
            {
                // A recent reading is worth a bounded wait only for a source whose workers the quota floor has to hold.
                var status = await source.RecentAsync((time ?? TimeProvider.System).GetUtcNow(), ct).ConfigureAwait(false);
                if (status is null || (status.Windows.Count == 0 && status.Error is not null))
                    unknown.AddRange(scoped.Select(w => w.Name));
            }
            foreach (var worker in users)
                Add(quotas, worker.Name, worker.QuotaScope, source, name, held);
            if (quotaLog is not null)
                await quotaLog.RecordAsync(sourceName, PeekOrNull(source), ct).ConfigureAwait(false);
        }

        return (quotas, unknown);
    }

    /// <summary>
    /// Gemini's and OpenCode's free allowances are per model (and OpenCode can mix <c>opencode/*</c> and
    /// <c>openrouter/*</c>), so the provider can look nearly unused while every model the worker may call is out.
    /// A block that ends within minutes (a per-minute limit) does not count.
    /// </summary>
    private bool AllFreeModelsBlocked(IFreeQuotaTracker tracker, string provider)
    {
        var soon = (time ?? TimeProvider.System).GetUtcNow().AddMinutes(10);
        if (provider == "gemini")
        {
            if (!options.Gemini.FreeTierOnly)
                return false;
            var models = WorkerDefaults.Resolve(provider, options).Models;
            return models.Count > 0 && models.All(m => tracker.CanAccept(provider, m) is { Allowed: false, RetryAt: { } at } && at > soon);
        }

        if (provider == "opencode")
        {
            var models = WorkerDefaults.Resolve(provider, options).Models;
            if (models.Count == 0 || !models.All(Routing.UnifiedRouteSelector.IsFreeModel))
                return false;
            return models.All(m =>
            {
                if (m.StartsWith("openrouter/", StringComparison.OrdinalIgnoreCase))
                    return tracker.GetSnapshot("openrouter").DailyExhausted
                        || (tracker.CanAccept("openrouter", m["openrouter/".Length..]) is { Allowed: false, RetryAt: { } orAt } && orAt > soon);
                if (OpenCodeWorker.IsOpenCodeFreeModel(m))
                    return tracker.CanAccept("opencode", m) is { Allowed: false, RetryAt: { } ocAt } && ocAt > soon;
                return false;
            });
        }

        return false;
    }

    private static ClaudeUsageStatus? PeekOrNull(IUsageSource source)
    {
        try { return source.Peek(); } catch (Exception) { return null; }
    }

    /// <summary>Adds the most used window matching <paramref name="scope"/>, or unscoped when omitted.</summary>
    private void Add(
        List<QuotaSignal> quotas, string worker, string? scope, IUsageSource source, Func<ClaudeUsageWindow, string> name,
        QuotaEstimate? held = null)
    {
        var router = options.Router;
        var now = (time ?? TimeProvider.System).GetUtcNow();
        // The 5h ("session") and 7d ("week") windows shared by every model carry what the runs in flight hold.
        ClaudeUsageWindow Held(ClaudeUsageWindow w) => held is null || w.Scope is not null ? w
            : w.Kind == "session" ? w with { UsedPercent = w.UsedPercent + held.FiveHourPoints }
            : w.Kind == "week" ? w with { UsedPercent = w.UsedPercent + held.SevenDayPoints }
            : w;
        double Paced(ClaudeUsageWindow w) => router.QuotaPacing
            ? QuotaPace.PacedPercent(Held(w), now, router.AvoidAtPercent, router.PaceCeilingPercent)
            : Held(w).UsedPercent;

        try
        {
            var all = source.Peek()?.Windows;
            if (all is null || all.Count == 0)
                return;
            List<ClaudeUsageWindow> set = [];
            if (!string.IsNullOrWhiteSpace(scope))
            {
                var wanted = scope.Trim();
                set = all.Where(w => w.Scope is { } s
                    && (string.Equals(s, wanted, StringComparison.OrdinalIgnoreCase)
                        || s.Contains(wanted, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            }
            if (set.Count == 0)
                set = all.Where(w => w.Scope is null).ToList();
            if (set.Count == 0 && string.IsNullOrWhiteSpace(scope))
                set = [.. all];
            if (set.Count == 0 && !string.IsNullOrWhiteSpace(scope))
            {
                // A scope that matches nothing never means "free": take the most pressed window of the whole source.
                set = [.. all];
                if (_warned.TryAdd(worker, 0))
                    logger?.LogWarning(
                        "Worker {Worker}: quota scope '{Scope}' matches no usage window; using the most used of all windows. Available scopes: {Available}",
                        worker, scope!.Trim(), string.Join(", ", all.Select(w => w.Scope ?? "(none)").Distinct()));
            }
            // The window that presses most for its pace, not the fullest one: a week nearly over at 80% presses less
            // than a session just started at 70%.
            // But one that is really used up comes first: the quota floor reads the real use of the window reported here.
            bool UsedUp(ClaudeUsageWindow w) =>
                router.MinRemainingPercent > 0 && Held(w).UsedPercent >= 100 - router.MinRemainingPercent;
            if (set.OrderByDescending(UsedUp).ThenByDescending(Paced).ThenByDescending(w => w.UsedPercent).FirstOrDefault() is { } window)
            {
                var withHeld = Held(window);
                quotas.Add(new QuotaSignal(worker, withHeld.UsedPercent, name(window), window.ResetsAt,
                    Paced(window) is var paced && paced != withHeld.UsedPercent ? paced : null,
                    router.QuotaPacing && QuotaPace.Idle([.. set.Select(Held)], now),
                    window.ResetsAt is not null && window.Duration is { } span && span > TimeSpan.Zero
                        ? QuotaPace.Elapsed(window, now)
                        : null,
                    held is null ? null : withHeld.UsedPercent - window.UsedPercent));
            }
        }
        catch (Exception)
        {
            // No reading, no signal.
        }
    }
}
