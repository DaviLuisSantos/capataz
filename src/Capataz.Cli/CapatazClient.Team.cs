using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core;

namespace Capataz.Cli;

public sealed partial class CapatazClient
{
    public async Task<JsonElement> TeamRequestAsync(HttpMethod method, string path, object? body, CancellationToken ct,
        string? memberId = null, string? memberToken = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: CapatazJson.Options);
        if (!string.IsNullOrWhiteSpace(memberId)) request.Headers.Add("X-Capataz-Member", memberId);
        if (!string.IsNullOrWhiteSpace(memberToken)) request.Headers.Add("X-Capataz-Member-Token", memberToken);
        using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        await EnsureSuccessAsync(response, timeout.Token).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<JsonElement>(CapatazJson.Options, timeout.Token).ConfigureAwait(false);
    }
}
