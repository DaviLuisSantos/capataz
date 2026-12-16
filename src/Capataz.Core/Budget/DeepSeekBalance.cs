using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Capataz.Core.Budget;

public enum BalanceState { Unknown, Available, Empty }

/// <summary>Whether a pay-per-use worker's account can pay for a run, read before the worker is offered or started.</summary>
public interface IWorkerBalance
{
    /// <summary>Unknown for a worker without a balance to read, and whenever the reading fails: that never excludes.</summary>
    Task<BalanceState> CheckAsync(string worker, CancellationToken ct);
}

/// <summary>
/// The DeepSeek balance behind dsh (<c>GET /user/balance</c>), with the key dsh itself reads from the environment.
/// Each reading is kept for <see cref="DshOptions.BalanceCacheSeconds"/>; a failed one for a minute at most.
/// </summary>
public sealed class DeepSeekBalance : IWorkerBalance
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    private readonly DshOptions _options;
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly Func<string, string?> _environment;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (Reading Reading, DateTimeOffset Until)? _cached;

    private sealed record Reading(BalanceState State, IReadOnlyList<UsageAmount>? Amounts);

    public DeepSeekBalance(DshOptions options, HttpClient? http = null, TimeProvider? time = null,
        Func<string, string?>? environment = null)
    {
        _options = options;
        _http = http ?? new HttpClient();
        _time = time ?? TimeProvider.System;
        _environment = environment ?? Environment.GetEnvironmentVariable;
    }

    public async Task<BalanceState> CheckAsync(string worker, CancellationToken ct)
    {
        if (!string.Equals(worker, "dsh", StringComparison.OrdinalIgnoreCase))
            return BalanceState.Unknown;
        return (await GetReadingAsync(ct).ConfigureAwait(false))?.State ?? BalanceState.Unknown;
    }

    /// <summary>
    /// One amount per currency, from the same reading and cache as <see cref="CheckAsync"/>. Null when there is no
    /// reading: check turned off, no key, or a failed call.
    /// </summary>
    public async Task<IReadOnlyList<UsageAmount>?> AmountsAsync(CancellationToken ct) =>
        (await GetReadingAsync(ct).ConfigureAwait(false))?.Amounts;

    private async Task<Reading?> GetReadingAsync(CancellationToken ct)
    {
        if (!_options.CheckBalance || _environment(_options.ApiKeyVariable) is not { Length: > 0 } key)
            return null;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _time.GetUtcNow();
            if (_cached is { } c && c.Until > now)
                return c.Reading;

            var reading = await ReadAsync(key, ct).ConfigureAwait(false);
            var keep = TimeSpan.FromSeconds(Math.Max(1, _options.BalanceCacheSeconds));
            if (reading.State == BalanceState.Unknown && keep > TimeSpan.FromMinutes(1))
                keep = TimeSpan.FromMinutes(1);
            _cached = (reading, now + keep);
            return reading;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Reading> ReadAsync(string key, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(RequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, _options.BalanceUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            // 402 is the provider's own "no balance"; any other failure says nothing about the account.
            if ((int)response.StatusCode == 402)
                return new Reading(BalanceState.Empty, null);
            if (!response.IsSuccessStatusCode)
                return new Reading(BalanceState.Unknown, null);
            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var amounts = ParseAmounts(body);
            return new Reading(Parse(body, _options.MinBalance), amounts.Count > 0 ? amounts : null);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new Reading(BalanceState.Unknown, null);
        }
    }

    /// <summary>The total held in each currency; empty when the body is invalid or holds no readable total.</summary>
    public static IReadOnlyList<UsageAmount> ParseAmounts(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("balance_infos", out var infos) || infos.ValueKind != JsonValueKind.Array)
                return [];

            var amounts = new List<UsageAmount>();
            foreach (var info in infos.EnumerateArray())
            {
                if (info.ValueKind != JsonValueKind.Object ||
                    !info.TryGetProperty("total_balance", out var t) || Amount(t) is not { } total)
                    continue;
                var currency = info.TryGetProperty("currency", out var c) && c.ValueKind == JsonValueKind.String
                    ? c.GetString()!.Trim().ToUpperInvariant()
                    : "";
                if (amounts.All(a => a.Currency != currency))
                    amounts.Add(new UsageAmount("Saldo", total, currency));
            }
            return amounts;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Empty when the account says it is not available or no currency holds more than <paramref name="minBalance"/>.
    /// </summary>
    public static BalanceState Parse(string body, decimal minBalance = 0)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return BalanceState.Unknown;
            if (root.TryGetProperty("is_available", out var available) && available.ValueKind == JsonValueKind.False)
                return BalanceState.Empty;
            if (!root.TryGetProperty("balance_infos", out var infos) || infos.ValueKind != JsonValueKind.Array)
                return available.ValueKind == JsonValueKind.True ? BalanceState.Available : BalanceState.Unknown;

            var totals = infos.EnumerateArray()
                .Select(i => i.ValueKind == JsonValueKind.Object && i.TryGetProperty("total_balance", out var t) ? Amount(t) : null)
                .Where(t => t is not null)
                .ToList();
            if (totals.Count == 0)
                return available.ValueKind == JsonValueKind.True ? BalanceState.Available : BalanceState.Unknown;
            return totals.Any(t => t > minBalance) ? BalanceState.Available : BalanceState.Empty;
        }
        catch (JsonException)
        {
            return BalanceState.Unknown;
        }
    }

    private static decimal? Amount(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetDecimal(out var n) => n,
        JsonValueKind.String when decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var s) => s,
        _ => null,
    };
}
