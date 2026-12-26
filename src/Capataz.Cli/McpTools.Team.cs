using System.Text.Json;

namespace Capataz.Cli;

public static partial class McpTools
{
    private static IEnumerable<JsonElement> TeamTools()
    {
        yield return Tool("capataz_add_member", "Add a member to this team.", Effect.Write, ["jobId", "member"], new()
        { ["jobId"] = JobId, ["member"] = new { type = "object", description = "Team member: id, role, optional rolePrompt, worker, model, effort, allowedTools, deniedTools and maxDepth." } });
        yield return Tool("capataz_remove_member", "Remove a member after its active attempt stops, preserving partial work.", Effect.Write, ["jobId", "memberId"], new()
        { ["jobId"] = JobId, ["memberId"] = Text("Member identifier.") });
        yield return Tool("capataz_create_task", "Add a task to the team plan after validating its dependencies.", Effect.Write, ["jobId", "task"], new()
        { ["jobId"] = JobId, ["task"] = new { type = "object", description = "Subtask with id, title, description, files, dependsOn, acceptance, worker and optional assignee/model/effort." } });
        yield return Tool("capataz_claim_task", "Claim a ready task. Returns the attemptId needed for updates.", Effect.Write, ["jobId", "subtaskId", "assignee"], new()
        { ["jobId"] = JobId, ["subtaskId"] = Text("Subtask identifier."), ["assignee"] = Text("Member identifier or captain.") });
        yield return Tool("capataz_update_task", "Update only the active attempt; stale attemptId is refused.", Effect.Write, ["jobId", "subtaskId", "attemptId", "status"], new()
        { ["jobId"] = JobId, ["subtaskId"] = Text("Subtask identifier."), ["attemptId"] = Text("Token returned by claim_task."), ["status"] = Text("running, succeeded, failed or cancelled."), ["report"] = Text("Result or progress report.") });
        yield return Tool("capataz_reassign_task", "Stop the old attempt before assigning a task. captain suspends automatic execution.", Effect.Write, ["jobId", "subtaskId", "assignee"], new()
        { ["jobId"] = JobId, ["subtaskId"] = Text("Subtask identifier."), ["assignee"] = Text("New member identifier or captain.") });
        yield return Tool("capataz_send_message", "Send a team message as the authenticated member. The sender cannot be chosen in the body.", Effect.Write, ["jobId", "to", "body"], new()
        { ["jobId"] = JobId, ["to"] = Text("Recipient member identifier or captain."), ["body"] = Text("Message text.") });
    }
}
