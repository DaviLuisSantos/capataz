using System.Collections.Concurrent;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

public sealed class TeamConflictException(string message) : InvalidOperationException(message);

/// <summary>Job-scoped membership and attempt ownership, shared by HTTP and the scheduler.</summary>
public sealed class TeamRoster(IEventStore store, IOptions<CapatazOptions> options, TimeProvider time)
{
    public sealed class TeamRun(Plan plan, SwarmBoard board)
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal readonly ConcurrentDictionary<string, ActiveAttempt> Active = new(StringComparer.Ordinal);
        internal readonly ConcurrentDictionary<string, PriorAttempt> Prior = new(StringComparer.Ordinal);
        internal readonly ConcurrentDictionary<string, TeamMemberSpec> Roster = new(StringComparer.Ordinal);
        internal readonly ConcurrentDictionary<string, string> Credentials = new(StringComparer.Ordinal);
        private TaskCompletionSource _changed = NewSignal();
        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Plan Plan { get; internal set; } = plan;
        public SwarmBoard Board { get; internal set; } = board;
        public IReadOnlyList<TeamMemberSpec> Members => Roster.Values.OrderBy(m => m.Id, StringComparer.Ordinal).ToArray();
        public Task Changed => _changed.Task;
        public void Signal() => _changed.TrySetResult();
        public void ResetSignal() { if (_changed.Task.IsCompleted) _changed = NewSignal(); }
        public PriorAttempt? TakePrior(string id) => Prior.TryRemove(id, out var prior) ? prior : null;
        public string? TokenFor(string memberId) => Credentials.GetValueOrDefault(memberId);
    }

    internal sealed record ActiveAttempt(string Token, CancellationTokenSource Stop, Task Task, PriorAttempt Prior);
    private readonly ConcurrentDictionary<string, Task<TeamRun>> _teams = new(StringComparer.Ordinal);

    public Task<TeamRun> GetAsync(string jobId, CancellationToken ct = default) =>
        _teams.GetOrAdd(jobId, id => LoadAsync(id, ct));

    private async Task<TeamRun> LoadAsync(string jobId, CancellationToken ct)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (!JobQueries.IsJobStream(events)) throw new KeyNotFoundException($"Job '{jobId}' not found.");
        var state = JobProjection.Fold(events, time.GetUtcNow());
        var plan = state.Plan ?? new Plan([]);
        var run = new TeamRun(plan, new SwarmBoard(plan, JobScheduler.PriorityOrder(plan),
            state.Subtasks.Where(s => s.Status == SubtaskStatus.Succeeded).Select(s => s.Id).ToArray()));
        foreach (var e in events)
        {
            if (e.Type == JobEventTypes.TeamCreated)
                foreach (var member in e.GetPayload<TeamCreated>().Profile.Members ?? []) run.Roster[member.Id] = member;
            else if (e.Type == JobEventTypes.TeamMemberAdded)
            {
                var member = e.GetPayload<TeamMemberAdded>().Member;
                run.Roster[member.Id] = member;
            }
            else if (e.Type == JobEventTypes.TeamMemberRemoved) run.Roster.TryRemove(e.GetPayload<TeamMemberRemoved>().MemberId, out _);
        }
        foreach (var member in run.Roster.Values) run.Credentials[member.Id] = Guid.NewGuid().ToString("N");
        return run;
    }

    public async Task<TeamRun> AttachAsync(string jobId, Plan plan, SwarmBoard board, CancellationToken ct)
    {
        var run = await GetAsync(jobId, ct).ConfigureAwait(false);
        run.Plan = plan;
        run.Board = board;
        return run;
    }

    public void Track(TeamRun run, string id, string token, CancellationTokenSource stop, Task task, PriorAttempt prior) =>
        run.Active[id] = new(token, stop, task, prior);

    public void Untrack(TeamRun run, string id, string token)
    {
        if (run.Active.TryGetValue(id, out var active) && active.Token == token)
        {
            run.Active.TryRemove(id, out _);
            active.Stop.Dispose();
        }
    }

    public async Task AddMemberAsync(string jobId, TeamMemberSpec member, CancellationToken ct = default, string? addedBy = null)
    {
        var run = await GetAsync(jobId, ct).ConfigureAwait(false);
        await run.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            CheckId(member.Id);
            var resolvedMaxDepth = member.MaxDepth ?? options.Value.Swarm.MemberMaxDepth;
            if (!string.IsNullOrWhiteSpace(addedBy) && addedBy != "captain")
            {
                if (!run.Roster.TryGetValue(addedBy, out var parent))
                    throw new UnauthorizedAccessException("Unknown parent member.");
                if ((parent.MaxDepth ?? 0) <= 0)
                    throw new UnauthorizedAccessException("Member delegation depth exhausted.");
                var parentLimit = parent.MaxDepth!.Value - 1;
                var childDepth = Math.Min(member.MaxDepth ?? parentLimit, parentLimit);
                resolvedMaxDepth = Math.Max(0, childDepth);
            }
            var history = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
            var lead = history.LastOrDefault(item => item.Type == JobEventTypes.TeamCreated)?.GetPayload<TeamCreated>().Lead
                ?? new LeadSnapshot(options.Value.Lead.Provider, options.Value.Lead.Model, options.Value.Lead.Effort);
            options.Value.Team.ToolPolicies.TryGetValue(member.Role, out var policy);
            member = member with
            {
                Worker = member.Worker ?? lead.Worker, Model = member.Model ?? lead.Model, Effort = member.Effort ?? lead.Effort,
                MaxDepth = resolvedMaxDepth,
                AllowedTools = member.AllowedTools is null ? policy?.AllowedTools : policy?.AllowedTools is null ? member.AllowedTools
                    : member.AllowedTools.Intersect(policy.AllowedTools, StringComparer.OrdinalIgnoreCase).ToArray(),
                DeniedTools = (member.DeniedTools ?? []).Concat(policy?.DeniedTools ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            };
            if (member.Id == "captain" || string.IsNullOrWhiteSpace(member.Role) || run.Roster.Count >= options.Value.Swarm.MaxMembers
                || run.Roster.ContainsKey(member.Id)) throw new TeamConflictException("Invalid, duplicate or excessive member.");
            await store.AppendAsync(jobId, JobEventTypes.TeamMemberAdded, new TeamMemberAdded(member), new(jobId, null), ct).ConfigureAwait(false);
            run.Roster[member.Id] = member;
            run.Credentials[member.Id] = Guid.NewGuid().ToString("N");
            run.Signal();
        }
        finally { run.Gate.Release(); }
    }

    public async Task RemoveMemberAsync(string jobId, string memberId, CancellationToken ct = default)
    {
        var run = await GetAsync(jobId, ct).ConfigureAwait(false);
        await run.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!run.Roster.ContainsKey(memberId)) throw new KeyNotFoundException("Unknown member.");
            foreach (var task in run.Plan.Subtasks.Where(s => s.Assignee == memberId || run.Board.Assignee(s.Id) == memberId).ToArray())
                await ReassignCoreAsync(jobId, run, task.Id, null, ct).ConfigureAwait(false);
            await store.AppendAsync(jobId, JobEventTypes.TeamMemberRemoved, new TeamMemberRemoved(memberId), new(jobId, null), ct).ConfigureAwait(false);
            run.Roster.TryRemove(memberId, out _);
            run.Credentials.TryRemove(memberId, out _);
            run.Signal();
        }
        finally { run.Gate.Release(); }
    }

    public async Task ReassignAsync(string jobId, string id, string? assignee, CancellationToken ct = default)
    {
        var run = await GetAsync(jobId, ct).ConfigureAwait(false);
        await run.Gate.WaitAsync(ct).ConfigureAwait(false);
        try { await ReassignCoreAsync(jobId, run, id, assignee, ct).ConfigureAwait(false); }
        finally { run.Gate.Release(); }
    }

    private async Task ReassignCoreAsync(string jobId, TeamRun run, string id, string? assignee, CancellationToken ct)
    {
        if (!run.Plan.Subtasks.Any(s => s.Id == id)) throw new KeyNotFoundException("Unknown subtask.");
        if (assignee is not (null or "captain") && !run.Roster.ContainsKey(assignee)) throw new KeyNotFoundException("Unknown member.");
        var previous = run.Board.AttemptId(id);
        // Revoke first. A result arriving during cancellation can never finish the replacement.
        run.Board.Cancel(id);
        if (run.Active.TryGetValue(id, out var active))
        {
            await active.Stop.CancelAsync().ConfigureAwait(false);
            try { await active.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
            catch (TimeoutException) { throw new TeamConflictException("The previous attempt has not stopped; reassignment remains suspended."); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            run.Prior[id] = active.Prior;
        }
        await store.AppendAsync(jobId, JobEventTypes.SubtaskReassigned, new SubtaskReassigned(id, assignee, previous), new(jobId, id), ct).ConfigureAwait(false);
        var replacement = assignee is not null ? run.Roster.GetValueOrDefault(assignee) : null;
        run.Plan = run.Plan with { Subtasks = run.Plan.Subtasks.Select(s => s.Id == id ? s with
        {
            Assignee = assignee, Worker = replacement?.Worker ?? s.Worker, Model = replacement?.Model ?? s.Model,
            Effort = replacement?.Effort ?? s.Effort, RolePrompt = replacement?.RolePrompt ?? s.RolePrompt,
        } : s).ToArray() };
        await store.AppendAsync(jobId, JobEventTypes.PlanAmended,
            new PlanAmendment(0, "reassigned", [], [run.Plan.Subtasks.Single(task => task.Id == id)], [],
                "Member reassignment", Subtask: id), new(jobId, id), ct).ConfigureAwait(false);
        run.Board.Revoke(id);
        run.Signal();
    }

    public async Task<Subtask> CreateTaskAsync(string jobId, Subtask task, CancellationToken ct = default)
    {
        var run = await GetAsync(jobId, ct).ConfigureAwait(false);
        await run.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            CheckId(task.Id);
            var proposed = run.Plan with { Subtasks = [.. run.Plan.Subtasks, task] };
            var history = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
            var qualityGates = history.LastOrDefault(item => item.Type == JobEventTypes.TeamCreated)?.GetPayload<TeamCreated>().Profile.QualityGates == true;
            var validation = PlanValidator.Validate(proposed, history
                .First(e => e.Type == JobEventTypes.JobCreated).GetPayload<JobCreated>().AllowedWorkers, qualityGates: qualityGates);
            if (!validation.IsValid) throw new ArgumentException(string.Join(" ", validation.Errors));
            run.Plan = validation.Plan!;
            run.Board.Amend(run.Plan, JobScheduler.PriorityOrder(run.Plan));
            await store.AppendAsync(jobId, JobEventTypes.TeamTaskCreated, new TeamTaskCreated(run.Plan.Subtasks.Single(s => s.Id == task.Id)), new(jobId, task.Id), ct).ConfigureAwait(false);
            run.Signal();
            return task;
        }
        finally { run.Gate.Release(); }
    }

    public async Task<string> ClaimTaskAsync(string jobId, string id, string assignee, CancellationToken ct = default)
    {
        var run = await GetAsync(jobId, ct).ConfigureAwait(false);
        await run.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (assignee != "captain" && !run.Roster.ContainsKey(assignee)) throw new KeyNotFoundException("Unknown member.");
            var token = run.Board.Claim(id, assignee) ?? throw new TeamConflictException("Task or member is already claimed, or dependencies are not ready.");
            await store.AppendAsync(jobId, JobEventTypes.SubtaskClaimed, new SubtaskClaimed(id,
                run.Plan.Subtasks.Single(s => s.Id == id).Worker, token, run.Board.Attempt(id), assignee), new(jobId, id), ct).ConfigureAwait(false);
            return token;
        }
        finally { run.Gate.Release(); }
    }

    public async Task UpdateTaskAsync(string jobId, string id, string attemptId, string status, string? report, CancellationToken ct = default)
    {
        var run = await GetAsync(jobId, ct).ConfigureAwait(false);
        await run.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (string.IsNullOrWhiteSpace(attemptId) || run.Board.AttemptId(id) != attemptId)
                throw new TeamConflictException("Stale attemptId.");
            if (status is not ("running" or "succeeded" or "failed" or "cancelled")) throw new ArgumentException("Unknown task status.");
            var task = run.Plan.Subtasks.Single(task => task.Id == id);
            if (status == "succeeded" && QualityGateEngine.IsGate(task))
            {
                var history = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
                if (history.LastOrDefault(item => item.Type == JobEventTypes.TeamCreated)?.GetPayload<TeamCreated>().Profile.QualityGates == true
                    && QualityGateEngine.Parse(report)?.Verdict != TaskVerdicts.Pass)
                    throw new TeamConflictException("A review gate requires a structured pass verdict.");
            }
            var accepted = status switch
            {
                "running" => run.Board.Start(id, attemptId),
                "succeeded" => run.Board.Succeed(id, attemptId),
                "failed" => run.Board.Fail(id, attemptId),
                _ => true,
            };
            if (!accepted) throw new TeamConflictException("Attempt is no longer active.");
            if (status == "cancelled") run.Board.Cancel(id);
            await store.AppendAsync(jobId, JobEventTypes.TeamTaskUpdated, new TeamTaskUpdated(id, attemptId, status, report), new(jobId, id), ct).ConfigureAwait(false);
            run.Signal();
        }
        finally { run.Gate.Release(); }
    }

    public static void CheckId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')) || id is "." or "..")
            throw new ArgumentException("Invalid team identifier.");
    }
}
