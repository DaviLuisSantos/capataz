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
    private (BalanceState State, DateTimeOffset Until)? _cached;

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
        if (!_options.CheckBalance || !string.Equals(worker, "dsh", StringComparison.OrdinalIgnoreCase))
            return BalanceState.Unknown;
        if (_environment(_options.ApiKeyVariable) is not { Length: > 0 } key)
            return BalanceState.Unknown;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _time.GetUtcNow();
            if (_cached is { } c && c.Until > now)
                return c.State;

            var state = await ReadAsync(key, ct).ConfigureAwait(false);
            var keep = TimeSpan.FromSeconds(Math.Max(1, _options.BalanceCacheSeconds));
            if (state == BalanceState.Unknown && keep > TimeSpan.FromMinutes(1))
                keep = TimeSpan.FromMinutes(1);
            _cached = (state, now + keep);
            return state;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<BalanceState> ReadAsync(string key, CancellationToken ct)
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
                return BalanceState.Empty;
            if (!response.IsSuccessStatusCode)
                return BalanceState.Unknown;
            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            return Parse(body, _options.MinBalance);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return BalanceState.Unknown;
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
