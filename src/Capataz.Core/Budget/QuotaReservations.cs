using Capataz.Core.Workers;

namespace Capataz.Core.Budget;

/// <param name="Quota">Share of the subscription windows the run is expected to use (only with <c>Budget:QuotaWeights</c> = fitted).</param>
public sealed record QuotaReservation(string Id, string Scope, string Worker, decimal EstimatedUsd, QuotaEstimate? Quota = null);

/// <summary>
/// Cost held back for runs in flight, so that parallel runs do not all pass the budget check on the same headroom.
/// The reconciliation happens on <see cref="Release"/>: the real cost is already in the event log (<c>WorkerFinished</c>).
/// </summary>
public interface IQuotaReservations
{
    QuotaReservation Reserve(string scope, string worker, decimal estimatedUsd, QuotaEstimate? quota = null);
    void Release(QuotaReservation r);
    decimal Outstanding(string scope);

    /// <summary>Points of each window held by the runs in flight of the scope; zero when none holds any.</summary>
    QuotaEstimate OutstandingQuota(string scope) => new(0, 0);
}

/// <summary>The scope a worker's reservations are counted in: all paid workers share one, the others have their own.</summary>
public static class QuotaScopes
{
    public const string Money = "money";

    public static string For(CapatazOptions options, string worker)
    {
        if (Capataz.Core.Stats.UsageCollector.IsMoneyWorker(options, worker))
            return Money;
        var entry = WorkerDefaults.Resolve(worker, options);
        return $"sub:{AccountKey(entry, worker)}";
    }

    /// <summary>
    /// The account a worker draws on: <c>source/scope</c> when it has both (the same scope name under two sources is
    /// two accounts), else the scope, else the source, else the worker itself.
    /// </summary>
    public static string AccountKey(WorkerEntry entry, string worker) =>
        entry.QuotaScope is { } scope && entry.QuotaSource is { } source
            ? $"{source}/{scope}"
            : entry.QuotaScope ?? entry.QuotaSource ?? worker;

    /// <summary>
    /// Points of the windows of <paramref name="source"/> held by the runs in flight: every worker drawing on the source
    /// shares its 5h and 7d windows, whatever its scope.
    /// </summary>
    public static QuotaEstimate HeldQuota(IQuotaReservations reservations, CapatazOptions options, string source)
    {
        double five = 0, seven = 0;
        var scopes = WorkerDefaults.KnownNames(options)
            .Where(n => string.Equals(WorkerDefaults.Resolve(n, options).QuotaSource, source, StringComparison.OrdinalIgnoreCase))
            .Select(n => For(options, n))
            .Distinct(StringComparer.Ordinal);
        foreach (var scope in scopes)
        {
            var held = reservations.OutstandingQuota(scope);
            five += held.FiveHourPoints;
            seven += held.SevenDayPoints;
        }
        return new QuotaEstimate(five, seven);
    }
}

/// <summary>In-memory, thread-safe implementation of <see cref="IQuotaReservations"/>.</summary>
public sealed class QuotaReservations : IQuotaReservations
{
    private readonly object _gate = new();
    private readonly Dictionary<string, QuotaReservation> _open = new(StringComparer.Ordinal);

    public QuotaReservation Reserve(string scope, string worker, decimal estimatedUsd, QuotaEstimate? quota = null)
    {
        var reservation = new QuotaReservation(Guid.NewGuid().ToString("N"), scope, worker, Math.Max(0m, estimatedUsd),
            quota is null ? null : new QuotaEstimate(Math.Max(0, quota.FiveHourPoints), Math.Max(0, quota.SevenDayPoints)));
        lock (_gate)
            _open[reservation.Id] = reservation;
        return reservation;
    }

    /// <summary>Releasing a reservation twice, or one that was never made, does nothing.</summary>
    public void Release(QuotaReservation r)
    {
        lock (_gate)
            _open.Remove(r.Id);
    }

    public decimal Outstanding(string scope)
    {
        lock (_gate)
            return _open.Values
                .Where(r => string.Equals(r.Scope, scope, StringComparison.Ordinal))
                .Sum(r => r.EstimatedUsd);
    }

    public QuotaEstimate OutstandingQuota(string scope)
    {
        lock (_gate)
        {
            var held = _open.Values
                .Where(r => r.Quota is not null && string.Equals(r.Scope, scope, StringComparison.Ordinal))
                .Select(r => r.Quota!)
                .ToList();
            return new QuotaEstimate(held.Sum(q => q.FiveHourPoints), held.Sum(q => q.SevenDayPoints));
        }
    }
}
