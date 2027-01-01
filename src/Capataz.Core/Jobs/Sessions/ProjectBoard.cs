using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>A job of another session, as the board shows it.</summary>
/// <param name="State">What it is doing or how it ended, in the words of the prompt.</param>
/// <param name="Files">What it changed and, while it runs, what its plan says it will change.</param>
/// <param name="FilesGuessed">The plan listed files without opening the repository.</param>
/// <param name="Branch">Where its work is; null when there is none to look at.</param>
public sealed record NeighborJob(
    string JobId, string Request, string State, IReadOnlyList<string> Files, bool FilesGuessed = false, string? Branch = null);

/// <summary>The jobs of the other sessions, newest first.</summary>
public sealed record BoardSnapshot(IReadOnlyList<NeighborJob> Active, IReadOnlyList<NeighborJob> Recent)
{
    public static readonly BoardSnapshot Empty = new([], []);
}

/// <summary>
/// What the other sessions of the project are doing and did: the jobs that are changing the same repository now and the ones
/// that finished within <c>Sessions:RecentHours</c>. It comes from the events alone, so no model is asked. The scope is the one
/// of the repository memory: without a project only jobs without one; in a project its jobs and, unless it is
/// <c>project_only</c>, the ones without a project. A failure here is only logged.
/// </summary>
public sealed class ProjectBoard(
    IEventStore events,
    IWorkspaceStore workspaces,
    IOptions<CapatazOptions> options,
    TimeProvider time,
    ILogger<ProjectBoard> logger)
{
    private const int MaxActive = 5;
    private const int MaxRecent = 5;
    private const int MaxThread = 50;

    private static readonly string[] EndTypes =
        [JobEventTypes.JobCompleted, JobEventTypes.JobFailed, JobEventTypes.JobCancelled];

    private readonly GitClient _git = new();

    private sealed record Scope(IReadOnlySet<string> Repos, string? WorkspaceId, bool OnlyWorkspace)
    {
        // A chat outside a repository has only its project to go by.
        public bool Has(string repoPath, string? workspaceId) =>
            (Repos.Count == 0 || Repos.Contains(ArmStatistics.RepoKey(repoPath)))
            && (workspaceId == WorkspaceId || (workspaceId is null && !OnlyWorkspace));
    }

    /// <summary>
    /// The block for the prompts of the job, recorded as <c>sessions.injected</c>; null when it is off, there is nobody else or
    /// it could not be read.
    /// </summary>
    public async Task<BoardNote?> ForJobAsync(string jobId, JobCreated job, CancellationToken ct)
    {
        try
        {
            // A paired run is a measurement: what the other runs did must not reach it.
            if (!options.Value.Sessions.Board || job.Paired is not null)
                return null;
            var note = BoardText.Write(await ReadAsync(jobId, job, ct).ConfigureAwait(false), options.Value.Sessions.MaxChars);
            if (note is not null)
                await events.AppendAsync(jobId, JobEventTypes.SessionsInjected, new SessionsInjected(note.JobIds, note.Hash),
                    new EventScope(jobId, null), ct).ConfigureAwait(false);
            return note;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read the other sessions of {Repo} for job {Job}", job.RepoPath, jobId);
            return null;
        }
    }

    /// <summary>The jobs of the other sessions; never the job itself nor the earlier ones of its own conversation.</summary>
    public async Task<BoardSnapshot> ReadAsync(string jobId, JobCreated job, CancellationToken ct)
    {
        if (await ScopeAsync(job, ct).ConfigureAwait(false) is not { } scope)
            return BoardSnapshot.Empty;
        var seen = await OwnThreadAsync(jobId, job, ct).ConfigureAwait(false);

        var active = new List<NeighborJob>();
        foreach (var id in (await events.ListUnfinishedJobIdsAsync(ct).ConfigureAwait(false)).OrderDescending(StringComparer.Ordinal))
        {
            if (active.Count == MaxActive)
                break;
            if (seen.Contains(id) || await FindAsync(id, scope, ct).ConfigureAwait(false) is not { State.IsTerminal: false } found)
                continue;
            seen.Add(id);
            if (Running(found.State, found.Changed) is { } neighbor)
                active.Add(neighbor);
        }

        var now = time.GetUtcNow();
        var ended = await events.ReadByTypesAsync(
            EndTypes, now.AddHours(-Math.Max(0, options.Value.Sessions.RecentHours)), DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        var recent = new List<NeighborJob>();
        foreach (var end in ended.Reverse())
        {
            if (recent.Count == MaxRecent)
                break;
            var id = end.JobId ?? end.TaskId;
            if (seen.Add(id) && await FindAsync(id, scope, ct).ConfigureAwait(false) is { State.IsTerminal: true } found
                && Finished(found.State, found.Changed) is { } neighbor)
                recent.Add(neighbor);
        }
        return new BoardSnapshot(active, recent);
    }

    /// <summary>Null when nothing ties the job to another one: a chat outside a repository and a project.</summary>
    private async Task<Scope?> ScopeAsync(JobCreated job, CancellationToken ct)
    {
        var workspaceId = string.IsNullOrWhiteSpace(job.WorkspaceId) ? null : job.WorkspaceId;
        if (string.IsNullOrWhiteSpace(job.RepoPath))
            return workspaceId is null ? null : new Scope(new HashSet<string>(), workspaceId, OnlyWorkspace: true);
        var mode = workspaceId is null
            ? null
            : (await workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false))?.Workspace.MemoryMode;
        return new Scope(await CheckoutsAsync(job.RepoPath, ct).ConfigureAwait(false), workspaceId,
            OnlyWorkspace: string.Equals(mode, WorkspaceMemoryModes.ProjectOnly, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The keys of every checkout of the repository: a session opened in a worktree is a neighbor of the main one.</summary>
    private async Task<IReadOnlySet<string>> CheckoutsAsync(string repoPath, CancellationToken ct)
    {
        const string prefix = "worktree ";
        var keys = new HashSet<string>(StringComparer.Ordinal) { ArmStatistics.RepoKey(repoPath) };
        if (!Directory.Exists(repoPath))
            return keys;
        var list = await _git.RunAsync(repoPath, ["worktree", "list", "--porcelain"], ct).ConfigureAwait(false);
        if (list.Success)
            keys.UnionWith(list.StdOut.Split('\n', StringSplitOptions.TrimEntries)
                .Where(l => l.StartsWith(prefix, StringComparison.Ordinal))
                .Select(l => ArmStatistics.RepoKey(l[prefix.Length..])));
        return keys;
    }

    /// <summary>The job and what it continues or was escalated from: its prompt already carries that conversation.</summary>
    private async Task<HashSet<string>> OwnThreadAsync(string jobId, JobCreated job, CancellationToken ct)
    {
        var own = new HashSet<string>(StringComparer.Ordinal) { jobId };
        var next = new Queue<string?>([job.ContinuesFrom, job.EscalatedFrom]);
        while (next.TryDequeue(out var id) && own.Count < MaxThread)
        {
            if (string.IsNullOrWhiteSpace(id) || !own.Add(id))
                continue;
            var created = (await events.ReadAsync(id, 0, ct).ConfigureAwait(false))
                .FirstOrDefault(e => e.Type == JobEventTypes.JobCreated)?.GetPayload<JobCreated>();
            next.Enqueue(created?.ContinuesFrom);
            next.Enqueue(created?.EscalatedFrom);
        }
        return own;
    }

    /// <summary>The job with the files it committed; null when it is not of the scope or has nothing to tell.</summary>
    private async Task<(JobState State, IReadOnlyList<string> Changed)?> FindAsync(string id, Scope scope, CancellationToken ct)
    {
        var stream = await events.ReadJobAsync(id, 0, ct).ConfigureAwait(false);
        if (stream.Count == 0 || stream[0].Type is not (JobEventTypes.JobCreated or JobEventTypes.JobAccepted))
            return null;
        var state = JobProjection.Fold(stream, time.GetUtcNow());
        if (state.Chat || state.Paired is not null || state.GitSync is not null || !scope.Has(state.RepoPath, state.WorkspaceId))
            return null;
        return (state, [.. stream.Where(e => e.Type == EventTypes.ChangesCommitted)
            .SelectMany(e => e.GetPayload<ChangesCommitted>().Files ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase)]);
    }

    /// <summary>Null for a job that changes no file.</summary>
    private static NeighborJob? Running(JobState job, IReadOnlyList<string> changed)
    {
        if (job.Question || job.PlanOnly)
            return null;
        var planned = job.Plan?.Subtasks ?? [];
        return new NeighborJob(job.Id, job.Prompt,
            job.Deferred ? "waiting in the queue" : job.Status is JobStatus.Preparing or JobStatus.Planning ? "planning" : "running",
            [.. changed.Union(planned.SelectMany(s => s.Files), StringComparer.OrdinalIgnoreCase)],
            planned.Any(s => s.FilesGuessed));
    }

    /// <summary>Null for one another job stands for, and for one cancelled before it changed anything.</summary>
    private static NeighborJob? Finished(JobState job, IReadOnlyList<string> changed)
    {
        if (job.EscalatedTo is not null || (job.Status == JobStatus.Cancelled && changed.Count == 0))
            return null;
        if (job.Status == JobStatus.Planned)
            return new NeighborJob(job.Id, job.Prompt, "planned only, nothing was changed", []);
        if (job.Question)
            return new NeighborJob(job.Id, job.Prompt,
                job.Status == JobStatus.Completed ? "question answered" : "question not answered", []);

        var state = job.Status switch
        {
            JobStatus.Completed when job.DoneOutside => "completed outside the repository, not verified",
            JobStatus.Completed when job.NoChanges => "completed, no file was changed",
            JobStatus.Completed when job.Unverified => "completed, not verified",
            JobStatus.Completed => "completed, verified",
            JobStatus.Cancelled => job.Paused ? "paused" : "cancelled",
            _ => "failed",
        };
        if (job.Discarded)
            return new NeighborJob(job.Id, job.Prompt, state + ", discarded", changed);
        if (job.Merged)
            return new NeighborJob(job.Id, job.Prompt, state + ", merged", changed);
        return new NeighborJob(job.Id, job.Prompt, job.NoChanges || changed.Count == 0 ? state : state + ", not merged",
            changed, Branch: job.IntegrationBranch);
    }
}
