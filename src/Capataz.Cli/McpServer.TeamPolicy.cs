using System.Text.Json;
using Capataz.Core.Contracts;

namespace Capataz.Cli;

public sealed partial class McpServer
{
    private sealed record MemberContext(string Id, string Role, IReadOnlyList<string>? AllowedTools = null,
        IReadOnlyList<string>? DeniedTools = null, int MaxDepth = 0);

    private static readonly HashSet<string> TeamMemberTools = new(StringComparer.Ordinal)
    {
        "capataz_create_task", "capataz_claim_task", "capataz_update_task", "capataz_reassign_task",
        "capataz_send_message", "capataz_team_status",
    };

    private static bool MemberAllows(MemberContext member, string tool) =>
        (WorkerTools.Contains(tool) || TeamMemberTools.Contains(tool)
            || member.MaxDepth > 0 && tool is "capataz_add_member" or "capataz_remove_member")
        && new ToolPolicy(member.AllowedTools, member.DeniedTools).Allows(tool);

    private async Task<(bool Required, MemberContext? Context)> ReadMemberContextAsync(CancellationToken ct)
    {
        var member = Variable("CAPATAZ_MEMBER_ID");
        var token = Variable("CAPATAZ_MEMBER_TOKEN");
        if (member is null && token is null) return (false, null);
        var job = Variable("CAPATAZ_JOB_ID");
        if (string.IsNullOrWhiteSpace(member) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(job))
            return (true, null);
        try
        {
            var json = await client.TeamRequestAsync(HttpMethod.Get, $"jobs/{Uri.EscapeDataString(job)}/member-context",
                null, ct, member, token).ConfigureAwait(false);
            var context = json.Deserialize<MemberContext>(Capataz.Core.CapatazJson.Options);
            return (true, context is not null && context.Id == member && !string.IsNullOrWhiteSpace(context.Role) ? context : null);
        }
        catch (Exception error) when (error is ApiException or HttpRequestException or JsonException or IOException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return (true, null);
        }
    }
}
