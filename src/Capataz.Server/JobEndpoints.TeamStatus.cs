using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

public static partial class JobEndpoints
{
    public static async Task<IResult> TeamStatusAsync(string id, IEventStore store, TeamRoster roster,
        TeamMailbox mailbox, IOptions<CapatazOptions> options, CancellationToken ct)
    {
        var events = await store.ReadJobAsync(id, 0, ct).ConfigureAwait(false);
        if (!events.Any(item => item.Type == Capataz.Core.Events.JobEventTypes.JobCreated)) return Results.NotFound();
        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
        var team = await roster.GetAsync(id, ct).ConfigureAwait(false);
        var messages = await mailbox.ListAsync(id, null, ct).ConfigureAwait(false);
        return Results.Ok(new
        {
            TeamStatus = state.TeamStatus ?? "active", state.ReviewRound, options.Value.Swarm.MaxReviewRounds, state.Verdicts,
            CoverageMatrix = (state.Plan?.Subtasks ?? []).Select(task => new
            {
                task.Id, task.Objective, task.Acceptance, task.InScope, task.Verify, task.Kind,
                Verdict = state.Verdicts.GetValueOrDefault(task.Id)?.Verdict,
            }),
            team.Members,
            UnreadMessages = messages.Where(message => message.ReadAt is null).GroupBy(message => message.To)
                .ToDictionary(group => group.Key, group => group.Count()),
        });
    }
}
