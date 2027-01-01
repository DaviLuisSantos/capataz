namespace Capataz.Server;

/// <summary>Counts calls by key in windows of one minute. Only for requests of other machines: local use has no limit.</summary>
public sealed class RemoteLimiter(TimeProvider time)
{
    /// <summary>Wrong or missing tokens, by address.</summary>
    public const int FailuresPerMinute = 20;
    /// <summary>Requests that change something, by address. Reading and the event streams are not counted.</summary>
    public const int WritesPerAddress = 120;
    /// <summary>The same, by token: who has it may come from many addresses.</summary>
    public const int WritesPerToken = 240;

    private const int MaxKeys = 4096;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, (DateTimeOffset Start, int Count)> _windows = [];

    /// <summary>Null when the call fits in <paramref name="limit"/>; otherwise how long until it does.</summary>
    public TimeSpan? Take(string key, int limit)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (_windows.Count >= MaxKeys)
                foreach (var old in _windows.Where(w => now - w.Value.Start >= Window).Select(w => w.Key).ToList())
                    _windows.Remove(old);
            var (start, count) = _windows.TryGetValue(key, out var w) && now - w.Start < Window ? w : (now, 0);
            if (count >= limit)
                return start + Window - now;
            _windows[key] = (start, count + 1);
            return null;
        }
    }
}
