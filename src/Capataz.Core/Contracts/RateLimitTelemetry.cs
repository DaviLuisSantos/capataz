using System.Collections.Concurrent;

namespace Capataz.Core.Contracts;

public sealed record RateLimitSnapshot(
    string Source,
    double? FiveHourUtilization,
    double? SevenDayUtilization,
    DateTimeOffset? FiveHourResetsAt,
    DateTimeOffset? SevenDayResetsAt,
    DateTimeOffset At);

/// <summary>
/// How one call moved a subscription's windows: the utilization (as the provider reports it) known before the call and
/// the last one its own stream reported. Kept on <c>worker.finished</c> so the quota cost of a call can be calibrated
/// later from its tokens. Before is the last reading of any call, so it may be stale (<see cref="BeforeAt"/>) or include
/// calls that ran at the same time (<see cref="Concurrent"/> = most other calls of the source seen running).
/// </summary>
public sealed record QuotaDelta(
    string Source,
    double? FiveHourBefore,
    double? FiveHourAfter,
    double? SevenDayBefore,
    double? SevenDayAfter,
    DateTimeOffset? BeforeAt,
    DateTimeOffset AfterAt,
    int Concurrent = 0);

/// <summary>The latest rate limit reading reported by each provider while it runs. Thread-safe.</summary>
public sealed class RateLimitTelemetry
{
    private readonly ConcurrentDictionary<string, RateLimitSnapshot> _latest = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _running = new(StringComparer.OrdinalIgnoreCase);

    public void Report(RateLimitSnapshot s) => _latest[s.Source] = s;

    public RateLimitSnapshot? Latest(string source) => _latest.TryGetValue(source, out var s) ? s : null;

    /// <summary>Starts tracking one call of <paramref name="source"/>; dispose it when the call ends.</summary>
    public RateLimitCall BeginCall(string source)
    {
        var running = _running.AddOrUpdate(source, 1, (_, n) => n + 1);
        return new RateLimitCall(this, source, Latest(source), running - 1);
    }

    internal int Running(string source) => _running.TryGetValue(source, out var n) ? n : 0;

    internal void EndCall(string source) => _running.AddOrUpdate(source, 0, (_, n) => Math.Max(0, n - 1));
}

/// <summary>
/// One call's view of the rate limit stream: the reading before it started and the last one it saw. Cheap: two
/// snapshots and a counter.
/// </summary>
public sealed class RateLimitCall : IDisposable
{
    private readonly RateLimitTelemetry _telemetry;
    private readonly string _source;
    private readonly RateLimitSnapshot? _before;
    private readonly object _gate = new();
    private RateLimitSnapshot? _after;
    private int _concurrent;
    private bool _ended;

    internal RateLimitCall(RateLimitTelemetry telemetry, string source, RateLimitSnapshot? before, int concurrent)
    {
        _telemetry = telemetry;
        _source = source;
        _before = before;
        _concurrent = concurrent;
    }

    /// <summary>The reading this call's stream builds on: its own last one, else the latest of the source.</summary>
    public RateLimitSnapshot? Previous
    {
        get
        {
            lock (_gate) return _after ?? _telemetry.Latest(_source) ?? _before;
        }
    }

    /// <summary>Reports a reading seen in this call's stream, to the shared telemetry too.</summary>
    public void Report(RateLimitSnapshot snapshot)
    {
        _telemetry.Report(snapshot);
        var others = _telemetry.Running(_source) - 1;
        lock (_gate)
        {
            _after = snapshot;
            _concurrent = Math.Max(_concurrent, others);
        }
    }

    /// <summary>The delta of this call; null when its stream reported no reading.</summary>
    public QuotaDelta? Delta
    {
        get
        {
            lock (_gate)
            {
                if (_after is null) return null;
                return new QuotaDelta(_source,
                    _before?.FiveHourUtilization, _after.FiveHourUtilization,
                    _before?.SevenDayUtilization, _after.SevenDayUtilization,
                    _before?.At, _after.At, _concurrent);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_ended) return;
            _ended = true;
        }
        _telemetry.EndCall(_source);
    }
}
