using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Capataz.Core.Fleet;

/// <summary>The central installation refused the batch; trying the same again will not help until something is changed.</summary>
public sealed class FleetRefusedException(string message) : Exception(message);

/// <summary>
/// Sends what the central installation does not have yet. The cursor is kept there, in the same transaction as the events:
/// a lost answer or a restart in the middle repeats a batch at most, and the repeated events are ignored.
/// </summary>
public sealed class FleetSender(FleetOutbox outbox, HttpClient http, Installation installation, Uri hub, string token)
{
    public const string Path = "fleet/events";

    /// <summary>Null until the central installation said where it is; also after a failure, so it is asked again.</summary>
    private FleetCursor? _cursor;

    /// <summary>Sends everything pending, batch by batch. Returns how many events went.</summary>
    public async Task<int> SendPendingAsync(CancellationToken ct)
    {
        var sent = 0;
        try
        {
            _cursor ??= await outbox.ResumeAsync(
                await PostAsync(new FleetBatch(installation, null, []), ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            var asked = false;
            while (await outbox.NextAsync(installation, _cursor, ct).ConfigureAwait(false) is { } batch)
            {
                await PostAsync(batch, ct).ConfigureAwait(false);
                _cursor = batch.Upto;
                sent += batch.Events.Count;
                asked = true;
            }
            // Nothing new: it still learns that this installation is alive.
            if (!asked)
                await PostAsync(new FleetBatch(installation, null, []), ct).ConfigureAwait(false);
            return sent;
        }
        catch
        {
            _cursor = null;
            throw;
        }
    }

    private async Task<FleetCursor> PostAsync(FleetBatch batch, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(hub, Path))
        {
            Content = JsonContent.Create(batch, options: CapatazJson.Options),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new FleetRefusedException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "the token was not accepted (401)",
                HttpStatusCode.MisdirectedRequest => "remote access is off there (421)",
                HttpStatusCode.NotFound => "it does not receive data from other installations (404)",
                HttpStatusCode.Conflict => "it is this same installation (409)",
                var status => $"it answered {(int)status}",
            });
        return await response.Content.ReadFromJsonAsync<FleetCursor>(CapatazJson.Options, ct).ConfigureAwait(false) ?? FleetCursor.Start;
    }

    /// <summary>The address of <c>Capataz:Fleet:Hub</c>, ending in a slash; null when it is not http or https.</summary>
    public static Uri? ParseHub(string? value)
    {
        var text = value?.Trim() ?? "";
        if (text.Length == 0)
            return null;
        if (!text.Contains("://", StringComparison.Ordinal))
            text = "http://" + text;
        return Uri.TryCreate(text.TrimEnd('/') + "/", UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : null;
    }
}
