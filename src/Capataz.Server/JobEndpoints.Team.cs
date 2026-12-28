using System.Security.Cryptography;
using System.Text;
using Capataz.Core.Contracts;
using Capataz.Core.Jobs;
using Microsoft.AspNetCore.Mvc;

namespace Capataz.Server;

public static partial class JobEndpoints
{
    public sealed record ClaimTeamTaskRequest(string Assignee);
    public sealed record UpdateTeamTaskRequest(string AttemptId, string Status, string? Report = null);
    public sealed record ReassignTeamTaskRequest(string? Assignee);
    public sealed record SendTeamMessageRequest(string To, string Body, string? From = null);

    private static void MapTeamRuntime(RouteGroupBuilder jobs)
    {
        jobs.MapPost("/{id}/members", AddTeamMemberAsync);
        jobs.MapDelete("/{id}/members/{memberId}", async (string id, string memberId, TeamRoster roster, CancellationToken ct) =>
            await TeamResult(async () => { await roster.RemoveMemberAsync(id, memberId, ct); return new { removed = memberId }; }));
        jobs.MapPost("/{id}/subtasks", async (string id, [FromBody] Subtask task, TeamRoster roster, CancellationToken ct) =>
            await TeamResult(async () => await roster.CreateTaskAsync(id, task, ct)));
        jobs.MapPost("/{id}/subtasks/{sid}/claim", async (string id, string sid, [FromBody] ClaimTeamTaskRequest body, TeamRoster roster, CancellationToken ct) =>
            await TeamResult(async () => new { attemptId = await roster.ClaimTaskAsync(id, sid, body.Assignee, ct) }));
        jobs.MapPatch("/{id}/subtasks/{sid}", UpdateTeamTaskAsync);
        jobs.MapPost("/{id}/subtasks/{sid}/reassign", async (string id, string sid, [FromBody] ReassignTeamTaskRequest body, TeamRoster roster, CancellationToken ct) =>
            await TeamResult(async () => { await roster.ReassignAsync(id, sid, body.Assignee, ct); return new { reassigned = sid, assignee = body.Assignee }; }));
        jobs.MapPost("/{id}/messages", SendTeamMessageAsync);
        jobs.MapGet("/{id}/messages", async (string id, string? to, TeamMailbox mailbox, CancellationToken ct) =>
            await TeamResult(async () => await mailbox.ListAsync(id, to, ct)));
        jobs.MapPost("/{id}/messages/{msgId}/read", async (string id, string msgId, HttpContext context, TeamRoster roster, TeamMailbox mailbox, CancellationToken ct) =>
            await TeamResult(async () =>
            {
                var sender = await AuthenticatedMemberAsync(id, context, roster, ct);
                await mailbox.MarkReadAsync(id, msgId, sender, ct);
                return new { read = msgId };
            }));
        jobs.MapGet("/{id}/member-context", async (string id, HttpContext context, TeamRoster roster, CancellationToken ct) =>
            await TeamResult(async () =>
            {
                var sender = await AuthenticatedMemberAsync(id, context, roster, ct);
                var member = (await roster.GetAsync(id, ct)).Members.SingleOrDefault(member => member.Id == sender)
                    ?? throw new UnauthorizedAccessException("Member context requires a member credential.");
                return new { member.Id, member.Role, member.AllowedTools, member.DeniedTools, member.MaxDepth };
            }));
    }

    public static Task<IResult> AddTeamMemberAsync(string id, [FromBody] TeamMemberSpec member, HttpContext context,
        TeamRoster roster, CancellationToken ct) =>
        TeamResult(async () =>
        {
            var addedBy = await AuthenticatedMemberAsync(id, context, roster, ct);
            await roster.AddMemberAsync(id, member, ct, addedBy);
            return (await roster.GetAsync(id, ct)).Members.Single(m => m.Id == member.Id);
        });

    public static Task<IResult> UpdateTeamTaskAsync(string id, string sid, UpdateTeamTaskRequest body, TeamRoster roster, CancellationToken ct) =>
        TeamResult(async () =>
        {
            await roster.UpdateTaskAsync(id, sid, body.AttemptId, body.Status, body.Report, ct);
            return new { updated = sid };
        });

    public static Task<IResult> SendTeamMessageAsync(string id, SendTeamMessageRequest body, HttpContext context,
        TeamRoster roster, TeamMailbox mailbox, CancellationToken ct) =>
        TeamResult(async () => await mailbox.SendAsync(id, await AuthenticatedMemberAsync(id, context, roster, ct), body.To, body.Body, ct));

    internal static async Task<string> AuthenticatedMemberAsync(string id, HttpContext context, TeamRoster roster, CancellationToken ct)
    {
        var member = context.Request.Headers["X-Capataz-Member"].ToString();
        if (string.IsNullOrWhiteSpace(member) || member == "captain") return "captain";
        var token = context.Request.Headers["X-Capataz-Member-Token"].ToString();
        var expected = (await roster.GetAsync(id, ct)).TokenFor(member);
        if (expected is null || string.IsNullOrEmpty(token)
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(token)))
            throw new UnauthorizedAccessException("Invalid member credential.");
        return member;
    }

    internal static async Task<IResult> TeamResult(Func<Task<object>> action)
    {
        try { return Results.Ok(await action().ConfigureAwait(false)); }
        catch (KeyNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
        catch (TeamConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (UnauthorizedAccessException ex) { return Results.Json(new { error = ex.Message }, statusCode: 403); }
    }
}
