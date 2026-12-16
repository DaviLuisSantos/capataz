using Capataz.Core.Events;
using Capataz.Core.Persistence;

namespace Capataz.Core.Budget;

/// <summary>
/// The usual usage of a subscription window at the same point as now, from the readings <see cref="QuotaLog"/> wrote.
/// The point is the time left until the reset, so it does not depend on time zones or clock changes. It only reads the
/// event store; it never asks a provider for its quota.
/// </summary>
public sealed class QuotaHistory(IEventStore store, TimeProvider time)
{
    private const int Compared = 4;
    private const int Required = 2;

    private static readonly TimeSpan FiveHours = TimeSpan.FromHours(5);
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);
    private static readonly TimeSpan Lookback = TimeSpan.FromDays(45);

    // Reported reset times of one window vary a little between readings.
    private static readonly TimeSpan Jitter = TimeSpan.FromMinutes(15);

    // One read of the store serves every window of a refresh.
    private readonly LazyReading<IReadOnlyList<QuotaRead>> _reads = new(time, TimeSpan.FromMinutes(1), async ct =>
    {
        var events = await store
            .ReadByTypesAsync([EventTypes.QuotaRead], time.GetUtcNow() - Lookback, DateTimeOffset.MaxValue, ct)
            .ConfigureAwait(false);
        var reads = new List<QuotaRead>(events.Count);
        foreach (var e in events)
        {
            try
            {
                reads.Add(e.GetPayload<QuotaRead>());
            }
            catch (Exception)
            {
                // An unreadable event leaves out only itself.
            }
        }

        return reads;
    });

    private readonly record struct Point(DateTimeOffset ResetsAt, DateTimeOffset FetchedAt, double UsedPercent);

    /// <summary>
    /// The mean usage, over the last 4 complete windows, of the reading closest to the same point of the window. Null
    /// without at least 2 windows that have a reading near enough (45 min for a 5-hour window, 12 h for a longer one).
    /// </summary>
    public async Task<double?> NormalAsync(
        string source, string kind, string? scope, DateTimeOffset? resetsAt, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (resetsAt is not { } current || current <= now)
            return null;

        var reads = await _reads.GetAsync(ct).ConfigureAwait(false);
        if (reads is null)
            return null;

        var points = new List<Point>();
        foreach (var read in reads)
        {
            if (!string.Equals(read.Source, source, StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var w in read.Windows ?? [])
            {
                if (w.ResetsAt is { } at && string.Equals(w.Kind, kind, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(w.Scope ?? "", scope ?? "", StringComparison.OrdinalIgnoreCase))
                    points.Add(new Point(at, read.FetchedAt, w.UsedPercent));
            }
        }

        var remaining = current - now;
        // Codex names its windows "primary" and "secondary": their length shows in how far ahead the resets were.
        var isShort = kind switch
        {
            "session" => true,
            "week" => false,
            _ => remaining <= FiveHours + Jitter && points.All(p => p.ResetsAt - p.FetchedAt <= FiveHours + Jitter),
        };
        var length = isShort ? FiveHours : Week;
        var tolerance = isShort ? TimeSpan.FromMinutes(45) : TimeSpan.FromHours(12);
        // Windows do not overlap. A weekly reset may move an hour with the clocks, or come early.
        var slack = isShort ? Jitter : TimeSpan.FromHours(12);

        points.Sort((a, b) => b.ResetsAt.CompareTo(a.ResetsAt));
        var latest = current - length + slack;
        if (now < latest)
            latest = now;

        var values = new List<double>();
        var windows = 0;
        for (var i = 0; i < points.Count && windows < Compared;)
        {
            var reset = points[i].ResetsAt;
            if (reset > latest)
            {
                i++;
                continue;
            }

            var target = reset - remaining;
            var closest = tolerance;
            double? used = null;
            for (; i < points.Count && reset - points[i].ResetsAt <= Jitter; i++)
            {
                var distance = (points[i].FetchedAt - target).Duration();
                if (distance <= closest)
                {
                    closest = distance;
                    used = points[i].UsedPercent;
                }
            }

            windows++;
            if (used is { } value)
                values.Add(value);
            latest = reset - length + slack;
        }

        return values.Count >= Required ? values.Average() : null;
    }
}
