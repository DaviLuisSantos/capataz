using System.Text.Json;

namespace Capataz.Cli;

public sealed partial class McpServer
{
    private async Task<string> ToolTeamAsync(string tool, JsonElement args, CancellationToken ct)
    {
        var jobId = RequiredString(args, "jobId");
        var memberId = Variable("CAPATAZ_MEMBER_ID");
        var token = Variable("CAPATAZ_MEMBER_TOKEN");
        if (!string.IsNullOrWhiteSpace(memberId) && jobId != Variable("CAPATAZ_JOB_ID"))
            throw new InvalidOperationException("A member may only change its own job.");
        var root = $"jobs/{Uri.EscapeDataString(jobId)}";
        var sid = OptionalString(args, "subtaskId");
        var taskPath = sid is null ? root + "/subtasks" : root + "/subtasks/" + Uri.EscapeDataString(sid);
        var (method, path, body) = tool switch
        {
            "capataz_add_member" => (HttpMethod.Post, root + "/members", (object)args.GetProperty("member")),
            "capataz_remove_member" => (HttpMethod.Delete, root + "/members/" + Uri.EscapeDataString(RequiredString(args, "memberId")), (object?)null),
            "capataz_create_task" => (HttpMethod.Post, taskPath, (object)args.GetProperty("task")),
            "capataz_claim_task" => (HttpMethod.Post, taskPath + "/claim", (object)new { assignee = RequiredString(args, "assignee") }),
            "capataz_update_task" => (HttpMethod.Patch, taskPath, (object)new { attemptId = RequiredString(args, "attemptId"), status = RequiredString(args, "status"), report = OptionalString(args, "report") }),
            "capataz_reassign_task" => (HttpMethod.Post, taskPath + "/reassign", (object)new { assignee = OptionalString(args, "assignee") }),
            "capataz_send_message" => (HttpMethod.Post, root + "/messages", (object)new { to = RequiredString(args, "to"), body = RequiredString(args, "body") }),
            _ => throw new KeyNotFoundException("Unknown team tool."),
        };
        return (await client.TeamRequestAsync(method, path, body, ct, memberId, token).ConfigureAwait(false)).GetRawText();
    }
}
