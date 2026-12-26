using System.Security.Cryptography;
using System.Text;
using Capataz.Core.Contracts;
using Capataz.Core.Jobs;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

public static partial class JobEndpoints
{
    public sealed record ClaimTeamTaskRequest(string Assignee);
    public sealed record UpdateTeamTaskRequest(string AttemptId, string Status, string? Report = null);
    public sealed record ReassignTeamTaskRequest(string? Assignee);
    public sealed record SendTeamMessageRequest(string To, string Body, string? From = null);

    private static void MapTeamRuntime(RouteGroupBuilder jobs)
    {
        jobs.MapPost("/{id}/members", async (string id, [FromBody] TeamMemberSpec member, TeamRoster roster, CancellationToken ct) =>
            await TeamResult(async () => { await roster.AddMemberAsync(id, member, ct); return member; }));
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
        jobs.MapGet("/{id}/team-status", async (string id, IEventStore store, TeamRoster roster, TeamMailbox mailbox, IOptions<CapatazOptions> options, CancellationToken ct) => TeamStatusAsync(id, store, roster, mailbox, options, ct));
        jobs.MapGet("/{id}/member-context", async (string id, HttpContext context, TeamRoster roster, CancellationToken ct) =>
            await TeamResult(async () =>
            {
                var sender = await AuthenticatedMemberAsync(id, context, roster, ct);
                var member = (await roster.GetAsync(id, ct)).Members.SingleOrDefault(member => member.Id == sender)
                    ?? throw new UnauthorizedAccessException("Member context requires a member credential.");
                return new { member.Id, member.Role, member.AllowedTools, member.DeniedTools, member.MaxDepth };
            }));
    }

    internal static Task<IResult> UpdateTeamTaskAsync(string id, string sid, UpdateTeamTaskRequest body, TeamRoster roster, CancellationToken ct) =>
        TeamResult(async () =>
        {
            await roster.UpdateTaskAsync(id, sid, body.AttemptId, body.Status, body.Report, ct);
            return new { updated = sid };
        });

    internal static Task<IResult> SendTeamMessageAsync(string id, SendTeamMessageRequest body, HttpContext context,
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

    internal static async Task<IResult> TeamStatusAsync(string id, IEventStore store, TeamRoster roster, TeamMailbox mailbox, IOptions<CapatazOptions> options, CancellationToken ct)
    {
        try
        {
            var events = await store.ReadJobAsync(id, 0, ct).ConfigureAwait(false);
            if (events.Count == 0 || events[0].Type is not (JobEventTypes.JobCreated or JobEventTypes.JobAccepted)) throw new KeyNotFoundException($"Job '{id}' not found.");
            var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
            var teamQuality = QualityGateProjection.Fold(events);
            var run = await roster.GetAsync(id, ct);

            var unreadMessages = await mailbox.UnreadAsync(id, "captain", ct).ConfigureAwait(false);

            return Results.Ok(new
            {
                teamStatus = teamQuality.TeamStatus,
                reviewRound = teamQuality.ReviewRound,
                maxReviewRounds = options.Value.Swarm.MaxReviewRounds,
                verdicts = teamQuality.Verdicts,
                coverageMatrix = teamQuality.Verdicts,
                members = run.Members,
                unreadMessages = unreadMessages,
            });
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound(new { error = $"Job '{id}' not found." });
        }
    }
}
