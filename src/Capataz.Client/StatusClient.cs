using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Capataz.Client;

/// <summary>
/// The fields of a <c>GET /jobs</c> summary the desktop app needs. A separate, dependency-free shape so the desktop exe
/// does not carry Capataz.Core (EF Core, SQLite); the server's JSON is camelCase with camelCase enum strings.
/// </summary>
public sealed record JobSnapshot
{
    public required string Id { get; init; }

    /// <summary>planning, planned, running, completed, failed, cancelled or preparing.</summary>
    public required string Status { get; init; }

    public string Prompt { get; init; } = "";
    public string RepoPath { get; init; } = "";
    public bool IsTerminal { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public string? Reason { get; init; }
    public string? FailureKind { get; init; }
    public string? EscalatedTo { get; init; }
    public string? ContinuesFrom { get; init; }
    public string? IntegrationBranch { get; init; }
    public bool Question { get; init; }
    public string? Warning { get; init; }
    public bool NoChanges { get; init; }
    public string? Partial { get; init; }
    public bool Merged { get; init; }
    public bool Discarded { get; init; }

    /// <summary>A tool approval or a worker's question is pending: either way the job waits for the user.</summary>
    public bool WaitingApproval { get => _waitingApproval || WaitingInput; init => _waitingApproval = value; }
    private readonly bool _waitingApproval;

    /// <summary>A worker's question has no answer yet.</summary>
    public bool WaitingInput { get; init; }

    /// <summary>Accepted and waiting for idle quota: nothing of it runs yet.</summary>
    public bool Deferred { get; init; }

    /// <summary>A run of a comparison: nobody is going to merge it, so its end asks for nothing.</summary>
    public bool Paired { get; init; }
}

/// <summary>Read-only polling client for the desktop app: /health and the job list.</summary>
public sealed class StatusClient : IDisposable
{
    public const string DefaultUrl = "http://127.0.0.1:5317/";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly HttpClient _http;

    public StatusClient(Uri baseUri, HttpMessageHandler? handler = null)
    {
        _http = handler is null
            ? new HttpClient { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(10) }
            : new HttpClient(handler, disposeHandler: false) { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(10) };
    }

    public Uri BaseUri => _http.BaseAddress!;

    /// <summary>CAPATAZ_URL (as the CLI reads it) or the default loopback address, always ending in '/'.</summary>
    public static Uri ResolveBaseUri(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) raw = DefaultUrl;
        if (!raw.EndsWith('/')) raw += "/";
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : new Uri(DefaultUrl);
    }

    public async Task<bool> IsHealthyAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var response = await _http.GetAsync("health", cts.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }

    /// <summary>Whether the config files were edited after the server started; false when it cannot tell.</summary>
    public async Task<bool> IsConfigRestartPendingAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var response = await _http.GetAsync("health", cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("configPendingRestart", out var pending) && pending.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }

    /// <summary>The server's version from /health ("version"); null when unreachable or absent.</summary>
    public async Task<string?> TryGetHealthVersionAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var response = await _http.GetAsync("health", cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String
                && v.GetString() is { Length: > 0 } s ? s : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    /// <summary>GET /admin/update/available: the newer version when one is available; null otherwise or on any failure.</summary>
    public async Task<string?> TryGetUpdateAvailableAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var response = await _http.GetAsync("admin/update/available", cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("available", out var a) || a.ValueKind != JsonValueKind.True
                || !root.TryGetProperty("latest", out var l) || l.ValueKind != JsonValueKind.String)
                return null;
            return l.GetString() is { Length: > 0 } s ? s : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    /// <summary>The newest <paramref name="limit"/> jobs; null when the server is not reachable or answered badly.</summary>
    public async Task<IReadOnlyList<JobSnapshot>?> TryListJobsAsync(int limit, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync($"jobs?limit={limit}", ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            return await response.Content.ReadFromJsonAsync<List<JobSnapshot>>(Json, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    public void Dispose() => _http.Dispose();

    /// <summary>
    /// POST /admin/update: asks the server to publish its checkout and restart itself (it waits for the running jobs
    /// first). Null on success; otherwise one readable line with the reason.
    /// </summary>
    public Task<string?> TryUpdateAsync(bool whenIdle, CancellationToken ct) => TryPostAsync("admin/update", whenIdle, ct);

    /// <summary>
    /// POST /config/apply: asks the server to restart itself so it reads the edited config. Null on success; otherwise
    /// one readable line with the reason.
    /// </summary>
    public Task<string?> TryRestartAsync(bool whenIdle, CancellationToken ct) => TryPostAsync("config/apply", whenIdle, ct);

    private async Task<string?> TryPostAsync(string path, bool whenIdle, CancellationToken ct)
    {
        try
        {
            using var response = await _http
                .PostAsync($"{path}?whenIdle={(whenIdle ? "true" : "false")}", null, ct)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return null;
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            try
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                var parts = new List<string>();
                if (root.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String && title.GetString() is { Length: > 0 } t)
                    parts.Add(t);
                if (root.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String && detail.GetString() is { Length: > 0 } d)
                    parts.Add(d);
                return parts.Count == 0 ? $"HTTP {(int)response.StatusCode}" : string.Join(" ", parts);
            }
            catch (JsonException)
            {
                return string.IsNullOrWhiteSpace(text) ? $"HTTP {(int)response.StatusCode}" : text.Trim();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return "cancelado";
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            return ex.Message;
        }
    }
}
