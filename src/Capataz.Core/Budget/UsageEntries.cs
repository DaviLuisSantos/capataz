namespace Capataz.Core.Budget;

/// <summary>
/// One usage window of an entry. Label is already in pt-BR ("5 horas", "Semana", "Hoje"). Ring: may be drawn as an arc.
/// Detail: text such as "12 de 50 pedidos". NormalPercent: the usual usage at this point of the window; null without
/// enough history.
/// </summary>
public sealed record UsageWindow(string Label, double UsedPercent, DateTimeOffset? ResetsAt = null, string? Detail = null, bool Ring = true,
    double? NormalPercent = null);

/// <summary>An amount of money or units. Currency: ISO code ("USD", "CNY") or "" for a plain number.</summary>
public sealed record UsageAmount(string Label, decimal Amount, string Currency, int? Calls = null);

/// <summary>
/// Usage of one provider or meter, as shown by the usage icons and the statistics screen.
/// Kind: "subscription" | "free" | "api" | "money" | "custom".
/// Mark: "claude" | "codex" | "gemini" | "thirdparty" | "openrouter" | "opencode" | "deepseek" | "money" | "letter".
/// Color: "#rrggbb", only for custom meters. Checking: no reading yet. Workers: names whose pause belongs to this entry.
/// StatsOnly: listed in the statistics screen, never as an icon.
/// LoginCommand: the command that logs in again ("claude auth login"); null = no login needed.
/// </summary>
public sealed record UsageEntry(
    string Id, string Name, string Short, string Mark, string? Color, string Kind,
    bool Active, bool Checking, bool Blocked,
    IReadOnlyList<UsageWindow> Windows, UsageAmount? Balance, IReadOnlyList<UsageAmount> Breakdown,
    IReadOnlyList<string> Workers, DateTimeOffset? FetchedAt, string? Error, string? Note, bool StatsOnly = false,
    string? LoginCommand = null);

/// <summary>
/// One read at a time, cached for <c>cacheFor</c>. <see cref="Peek"/> returns the last value at once (null before the first)
/// and refreshes an expired one in the background; an exception in <c>read</c> keeps the last value and is never unobserved.
/// A failed read also counts for the cache period, so a broken source is not retried on every call.
/// </summary>
public sealed class LazyReading<T>(TimeProvider time, TimeSpan cacheFor, Func<CancellationToken, Task<T>> read)
    where T : class
{
    private readonly object _gate = new();
    private T? _value;
    private DateTimeOffset? _readAt;
    private Task<T?>? _inFlight;

    /// <summary>Returns the last value without waiting, starting a background read when it has expired.</summary>
    public T? Peek()
    {
        lock (_gate)
        {
            _ = Current();
            return _value;
        }
    }

    /// <summary>
    /// Returns the cached value while it is fresh, otherwise waits for the (shared) read. Cancelling stops only this wait,
    /// not the read itself.
    /// </summary>
    public Task<T?> GetAsync(CancellationToken ct)
    {
        Task<T?> task;
        lock (_gate)
            task = Current();
        return task.WaitAsync(ct);
    }

    // Must be called under _gate.
    private Task<T?> Current()
    {
        if (_inFlight is not null)
            return _inFlight;
        if (_readAt is { } at && time.GetUtcNow() - at < cacheFor)
            return Task.FromResult(_value);
        // Task.Run: a read that blocks before its first await must not hold up Peek or the lock.
        return _inFlight = Task.Run(RefreshAsync);
    }

    private async Task<T?> RefreshAsync()
    {
        T? fresh = null;
        try
        {
            fresh = await read(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Keep the last value; callers only ever see readings.
        }

        lock (_gate)
        {
            if (fresh is not null)
                _value = fresh;
            _readAt = time.GetUtcNow();
            _inFlight = null;
            return _value;
        }
    }
}
