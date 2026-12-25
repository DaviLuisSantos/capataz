using System.Globalization;
using System.Text.Json;

namespace Capataz.Core.Workers;

/// <summary>
/// What the Anthropic API key spent in the current UTC month, kept in a file, and the monthly limit over it. Every call
/// reserves the most it can cost before it starts and settles for what it did cost, so calls in parallel cannot pass the
/// limit together. A file that cannot be read stops the calls while there is a limit: the spend is not known.
/// </summary>
public sealed class AnthropicSpend
{
    private readonly Func<decimal?> _limit;
    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private string _month;
    private decimal _spent;
    private decimal _reserved;
    private bool _unreadable;

    public AnthropicSpend(Func<decimal?> limit, string path, TimeProvider time)
    {
        (_limit, _path, _time) = (limit, path, time);
        _month = CurrentMonth();
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<State>(File.ReadAllText(path)) is { } state && state.Month == _month)
                _spent = state.SpentUsd;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _unreadable = true;
        }
    }

    /// <summary>The monthly limit in US$; null = none.</summary>
    public decimal? LimitUsd => _limit() is { } limit ? Math.Max(0, limit) : null;

    public decimal SpentUsd { get { lock (_gate) { Roll(); return _spent; } } }

    /// <summary>The first instant of the next UTC month.</summary>
    public DateTimeOffset ResetsAt
    {
        get
        {
            var now = _time.GetUtcNow();
            return new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1);
        }
    }

    /// <summary>Why no call may start now; null while there is room.</summary>
    public string? Refusal
    {
        get
        {
            lock (_gate)
            {
                Roll();
                return RefusalOf(0.01m);
            }
        }
    }

    /// <summary>
    /// Holds <paramref name="mostUsd"/> until the call settles; with <paramref name="partial"/>, holds what is left when
    /// that is less. Null, with the reason, when it does not fit.
    /// </summary>
    public Reservation? Reserve(decimal mostUsd, bool partial, out string? refusal)
    {
        lock (_gate)
        {
            Roll();
            refusal = RefusalOf(partial ? Math.Min(mostUsd, 0.05m) : mostUsd);
            if (refusal is not null)
                return null;
            var held = LimitUsd is { } limit ? Math.Min(mostUsd, limit - _spent - _reserved) : mostUsd;
            _reserved += held;
            return new Reservation(this, held);
        }
    }

    private string? RefusalOf(decimal needed)
    {
        if (LimitUsd is not { } limit)
            return null;
        if (_unreadable)
            return $"the Anthropic API spend file cannot be read ({_path}); delete it to start the month over";
        return _spent + _reserved + needed <= limit
            ? null
            : string.Create(CultureInfo.InvariantCulture,
                $"Anthropic API monthly limit reached (US$ {_spent:0.00} spent and {_reserved:0.00} held by calls in progress, of {limit:0.00})");
    }

    private void Settle(decimal held, decimal cost)
    {
        lock (_gate)
        {
            Roll();
            _reserved -= held;
            if (cost <= 0)
                return;
            _spent += cost;
            // An unreadable file is not replaced: it would pass a partial spend off as the whole month's.
            if (_unreadable)
                return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
                var temp = _path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(new State(_month, _spent)));
                File.Move(temp, _path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still counted in memory; the next call writes the total again.
            }
        }
    }

    private void Roll()
    {
        var month = CurrentMonth();
        if (month == _month)
            return;
        (_month, _spent) = (month, 0);
    }

    private string CurrentMonth() => _time.GetUtcNow().ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private sealed record State(string Month, decimal SpentUsd);

    /// <summary>The room one call holds. Disposed without <see cref="Settle"/>, the call cost nothing.</summary>
    public sealed class Reservation(AnthropicSpend owner, decimal heldUsd) : IDisposable
    {
        private int _done;

        public decimal HeldUsd => heldUsd;

        public void Settle(decimal costUsd)
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
                owner.Settle(heldUsd, costUsd);
        }

        public void Dispose() => Settle(0);
    }
}

/// <summary>The balance checks of the paid providers, by worker: DeepSeek's account and the limit of the Anthropic key.</summary>
public sealed class ProviderBalances(IWorkerBalance deepSeek, AnthropicSpend anthropic) : IWorkerBalance
{
    public Task<BalanceState> CheckAsync(string worker, CancellationToken ct) =>
        string.Equals(worker, AnthropicOptions.ProviderName, StringComparison.OrdinalIgnoreCase)
            ? Task.FromResult(anthropic.Refusal is null ? BalanceState.Unknown : BalanceState.Empty)
            : deepSeek.CheckAsync(worker, ct);
}
