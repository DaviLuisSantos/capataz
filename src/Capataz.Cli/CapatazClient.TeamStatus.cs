using System.Text.Json;

namespace Capataz.Cli;

public sealed partial class CapatazClient
{
    public Task<JsonElement> GetTeamStatusAsync(string jobId, CancellationToken ct) =>
        SendAsync<JsonElement>(HttpMethod.Get, $"jobs/{Uri.EscapeDataString(jobId)}/team-status", null, ct);
}
