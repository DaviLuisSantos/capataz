using Capataz.Core.Workers;

namespace Capataz.Core.Budget;

public sealed record QuotaReservation(string Id, string Scope, string Worker, decimal EstimatedUsd);

/// <summary>
/// Cost held back for runs in flight, so that parallel runs do not all pass the budget check on the same headroom.
/// The reconciliation happens on <see cref="Release"/>: the real cost is already in the event log (<c>WorkerFinished</c>).
/// </summary>
public interface IQuotaReservations
{
    QuotaReservation Reserve(string scope, string worker, decimal estimatedUsd);
    void Release(QuotaReservation r);
    decimal Outstanding(string scope);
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
        return $"sub:{entry.QuotaScope ?? entry.QuotaSource ?? worker}";
    }
}

/// <summary>In-memory, thread-safe implementation of <see cref="IQuotaReservations"/>.</summary>
public sealed class QuotaReservations : IQuotaReservations
{
    private readonly object _gate = new();
    private readonly Dictionary<string, QuotaReservation> _open = new(StringComparer.Ordinal);

    public QuotaReservation Reserve(string scope, string worker, decimal estimatedUsd)
    {
        var reservation = new QuotaReservation(Guid.NewGuid().ToString("N"), scope, worker, Math.Max(0m, estimatedUsd));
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
}
