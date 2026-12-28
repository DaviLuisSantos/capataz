using System.Collections.Concurrent;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Persistence;

namespace Capataz.Core.Jobs;

/// <summary>Idle sessions cost no worker call. Their identity and fallback summary survive a server restart.</summary>
public sealed class MemberPool(IEventStore store, TimeProvider time)
{
    private readonly ConcurrentDictionary<(string Job, string Member), (MemberSession Session, string? Summary)> _sessions = new();
    private readonly ConcurrentDictionary<(string Job, string Member), bool> _woken = new();
    public event Action<string, string>? Woken;

    public async Task<MemberSession?> GetAsync(string jobId, string memberId, CancellationToken ct = default)
    {
        if (_sessions.TryGetValue((jobId, memberId), out var found)) return found.Session;
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        var saved = events.Where(e => e.Type == JobEventTypes.TeamMemberSession).Select(e => e.GetPayload<TeamMemberSession>())
            .LastOrDefault(e => e.Session.MemberId == memberId);
        if (saved is null) return null;
        _sessions[(jobId, memberId)] = (saved.Session, saved.Summary);
        return saved.Session;
    }

    public string? Summary(string jobId, string memberId) => _sessions.GetValueOrDefault((jobId, memberId)).Summary;

    public async Task<MemberSession?> StartAsync(string jobId, string memberId, string worker, CancellationToken ct = default)
    {
        ConsumeWoken(jobId, memberId);
        var prior = await GetAsync(jobId, memberId, ct).ConfigureAwait(false);
        var session = new MemberSession(memberId, worker, prior?.Worker == worker ? prior.SessionId : "", "running", time.GetUtcNow());
        await SaveAsync(jobId, session, Summary(jobId, memberId), ct).ConfigureAwait(false);
        return prior?.Worker == worker ? prior : null;
    }

    public Task IdleAsync(string jobId, string memberId, string worker, string? sessionId, string? summary, CancellationToken ct = default) =>
        SaveAsync(jobId, new MemberSession(memberId, worker, sessionId ?? "", "idle", time.GetUtcNow()), summary, ct);

    public void MarkWoken(string jobId, string memberId) => _woken[(jobId, memberId)] = true;

    public bool IsWoken(string jobId, string memberId) => _woken.ContainsKey((jobId, memberId));

    public bool ConsumeWoken(string jobId, string memberId) => _woken.TryRemove((jobId, memberId), out _);

    public void Wake(string jobId, string memberId)
    {
        MarkWoken(jobId, memberId);
        Woken?.Invoke(jobId, memberId);
    }

    private async Task SaveAsync(string jobId, MemberSession session, string? summary, CancellationToken ct)
    {
        await store.AppendAsync(jobId, JobEventTypes.TeamMemberSession, new TeamMemberSession(session, summary), new EventScope(jobId, null), ct).ConfigureAwait(false);
        _sessions[(jobId, session.MemberId)] = (session, summary);
    }
}
