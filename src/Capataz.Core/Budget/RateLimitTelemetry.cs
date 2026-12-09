using System.Collections.Concurrent;

namespace Capataz.Core.Budget;

public sealed record RateLimitSnapshot(
    string Source,
    double? FiveHourUtilization,
    double? SevenDayUtilization,
    DateTimeOffset? FiveHourResetsAt,
    DateTimeOffset? SevenDayResetsAt,
    DateTimeOffset At);

/// <summary>The latest rate limit reading reported by each provider while it runs. Thread-safe.</summary>
public sealed class RateLimitTelemetry
{
    private readonly ConcurrentDictionary<string, RateLimitSnapshot> _latest = new(StringComparer.OrdinalIgnoreCase);

    public void Report(RateLimitSnapshot s) => _latest[s.Source] = s;

    public RateLimitSnapshot? Latest(string source) => _latest.TryGetValue(source, out var s) ? s : null;
}
