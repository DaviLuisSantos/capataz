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
}
