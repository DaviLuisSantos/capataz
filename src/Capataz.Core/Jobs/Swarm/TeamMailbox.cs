using System.Text.Json;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>The event stream is authoritative; the JSONL inbox is a readable mirror.</summary>
public sealed class TeamMailbox(IEventStore store, DataPaths paths, TeamRoster roster, MemberPool pool,
    SubtaskSteerer steerer, IOptions<CapatazOptions> options, TimeProvider time)
{
    private readonly SemaphoreSlim _write = new(1, 1);

    public async Task<TeamMessage> SendAsync(string jobId, string authenticatedSender, string to, string body, CancellationToken ct)
    {
        if (!options.Value.Swarm.MailboxEnabled) throw new TeamConflictException("Team mailbox is disabled.");
        TeamRoster.CheckId(jobId);
        TeamRoster.CheckId(to);
        var run = await roster.GetAsync(jobId, ct).ConfigureAwait(false);
        if (authenticatedSender != "captain" && !run.Members.Any(m => m.Id == authenticatedSender))
            throw new UnauthorizedAccessException("Unknown authenticated sender.");
        if (to != "captain" && !run.Members.Any(m => m.Id == to)) throw new KeyNotFoundException("Unknown recipient.");
        if (string.IsNullOrWhiteSpace(body) || body.Length > 16000) throw new ArgumentException("Message must contain 1 to 16000 characters.");
        var message = new TeamMessage(Guid.CreateVersion7().ToString("N"), authenticatedSender, to, body.Trim(), time.GetUtcNow());
        await _write.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await store.AppendAsync(jobId, JobEventTypes.TeamMessageSent, new TeamMessageSent(message), new(jobId, null), ct).ConfigureAwait(false);
            var directory = Path.Combine(paths.Root, "jobs", jobId, "inbox");
            Directory.CreateDirectory(directory);
            await File.AppendAllTextAsync(Path.Combine(directory, to + ".jsonl"), JsonSerializer.Serialize(message, CapatazJson.Options) + "\n", ct).ConfigureAwait(false);
        }
        finally { _write.Release(); }
        var active = run.Plan.Subtasks.FirstOrDefault(s => (s.Assignee ?? s.Id) == to && run.Board.AttemptId(s.Id) is not null);
        if (active is not null && await steerer.TellAsync(jobId, active.Id, $"Message from {authenticatedSender}: {message.Body}", ct).ConfigureAwait(false) is not null)
            await MarkReadAsync(jobId, message.Id, to, ct).ConfigureAwait(false);
        else pool.Wake(jobId, to);
        run.Signal();
        return message;
    }

    public async Task<IReadOnlyList<TeamMessage>> ListAsync(string jobId, string? to = null, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (!JobQueries.IsJobStream(events)) throw new KeyNotFoundException("Unknown job.");
        var read = events.Where(e => e.Type == JobEventTypes.TeamMessageRead).Select(e => e.GetPayload<TeamMessageRead>())
            .GroupBy(e => e.MessageId).ToDictionary(g => g.Key, g => g.Last().ReadAt);
        return events.Where(e => e.Type == JobEventTypes.TeamMessageSent).Select(e => e.GetPayload<TeamMessageSent>().Message)
            .Where(m => to is null || m.To == to).Select(m => read.TryGetValue(m.Id, out var at) ? m with { ReadAt = at } : m).ToArray();
    }

    public async Task<int> UnreadAsync(string jobId, string memberId, CancellationToken ct = default) =>
        (await ListAsync(jobId, memberId, ct).ConfigureAwait(false)).Count(m => m.ReadAt is null);

    public async Task MarkReadAsync(string jobId, string messageId, string authenticatedRecipient, CancellationToken ct = default)
    {
        var message = (await ListAsync(jobId, null, ct).ConfigureAwait(false)).FirstOrDefault(m => m.Id == messageId)
            ?? throw new KeyNotFoundException("Unknown message.");
        if (message.To != authenticatedRecipient && authenticatedRecipient != "captain") throw new UnauthorizedAccessException("Only the recipient can mark a message read.");
        if (message.ReadAt is not null) return;
        await store.AppendAsync(jobId, JobEventTypes.TeamMessageRead,
            new TeamMessageRead(messageId, message.To, time.GetUtcNow()), new(jobId, null), ct).ConfigureAwait(false);
    }

    public async Task<string?> TakePromptAsync(string jobId, string memberId, CancellationToken ct)
    {
        var unread = (await ListAsync(jobId, memberId, ct).ConfigureAwait(false)).Where(m => m.ReadAt is null).ToArray();
        foreach (var message in unread) await MarkReadAsync(jobId, message.Id, memberId, ct).ConfigureAwait(false);
        return unread.Length == 0 ? null : string.Join("\n", unread.Select(m => $"[{m.From}] {m.Body}"));
    }
}
