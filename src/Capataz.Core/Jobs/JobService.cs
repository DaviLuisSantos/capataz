using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

public sealed class JobValidationException(IDictionary<string, string[]> errors)
    : Exception("The job request is invalid.")
{
    public IDictionary<string, string[]> Errors { get; } = errors;
}

public enum JobDiffStatus { Ok, NotFound, NotFinished, NoIntegration }

public sealed record JobDiff(JobDiffStatus Status, string? Diff);

public enum JobDiscardStatus { Ok, NotFound, NotFinished }

public sealed record JobDiscardResult(JobDiscardStatus Status, IReadOnlyList<string> Deleted);

/// <summary>Application service behind the /jobs API.</summary>
public sealed class JobService(
    IEventStore store,
    WorktreeManager worktrees,
    WorkerRegistry workers,
    JobRunnerHost host)
{
    public static readonly IReadOnlyList<string> DefaultAllowedWorkers = ["dsh", "codex"];

    public async Task<JobState> CreateAsync(CreateJobRequest request, CancellationToken ct = default)
    {
        var errors = new Dictionary<string, string[]>();
        void Error(string field, string message) => errors[field] = [message];

        if (string.IsNullOrWhiteSpace(request.Prompt))
            Error("prompt", "A prompt is required.");
        // The spec asks for it; the final check of the whole job is for a later milestone.
        if (string.IsNullOrWhiteSpace(request.TestCommand))
            Error("testCommand", "A test command is required.");

        var skipPlan = request.SkipPlan ?? false;
        var allowed = new List<string>();
        IReadOnlyList<string> candidates = request.AllowedWorkers is { Count: > 0 } requested
            ? requested
            : skipPlan ? ["dsh"] : DefaultAllowedWorkers;
        foreach (var name in candidates)
        {
            if (string.IsNullOrWhiteSpace(name) || workers.Find(name.Trim()) is not { } worker)
            {
                Error("allowedWorkers", $"Unknown worker '{name}'. Available: {string.Join(", ", workers.Names.Order())}.");
                break;
            }
            if (!allowed.Contains(worker.Name))
                allowed.Add(worker.Name);
        }

        string? repoRoot = null;
        string? baseCommit = null;
        var baseRef = string.IsNullOrWhiteSpace(request.BaseRef) ? "HEAD" : request.BaseRef.Trim();
        if (string.IsNullOrWhiteSpace(request.RepoPath))
            Error("repoPath", "repoPath is required.");
        else if (!Path.IsPathFullyQualified(request.RepoPath))
            Error("repoPath", "repoPath must be an absolute path.");
        else
        {
            repoRoot = await worktrees.GetRepositoryRootAsync(request.RepoPath, ct).ConfigureAwait(false);
            if (repoRoot is null)
                Error("repoPath", $"'{request.RepoPath}' is not a git repository.");
            else
            {
                baseCommit = await worktrees.ResolveCommitAsync(repoRoot, baseRef, ct).ConfigureAwait(false);
                if (baseCommit is null)
                    Error("baseRef", $"'{baseRef}' does not resolve to a commit in {repoRoot}.");
            }
        }

        if (errors.Count > 0)
            throw new JobValidationException(errors);

        var jobId = Guid.CreateVersion7().ToString("N");
        var job = new JobCreated(
            repoRoot!,
            request.Prompt!,
            request.TestCommand!.Trim(),
            string.IsNullOrWhiteSpace(request.BuildCommand) ? null : request.BuildCommand.Trim(),
            allowed,
            baseRef,
            baseCommit!,
            request.PlanOnly ?? false,
            request.ForceClaude ?? false,
            skipPlan);
        var created = await store.AppendAsync(jobId, JobEventTypes.JobCreated, job, new EventScope(jobId, null), ct).ConfigureAwait(false);
        host.Start(jobId, job);
        return JobProjection.Fold([created], DateTimeOffset.UtcNow);
    }

    public async Task<JobState?> GetAsync(string jobId, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        // Only a stream that is itself a job starts with job.created; task streams of the same id do not exist.
        return events.Count == 0 || events[0].Type != JobEventTypes.JobCreated
            ? null
            : JobProjection.Fold(events, DateTimeOffset.UtcNow);
    }

    /// <summary>Unified diff from the job's base commit to its integration branch.</summary>
    public async Task<JobDiff> DiffAsync(string jobId, CancellationToken ct = default)
    {
        var state = await GetAsync(jobId, ct).ConfigureAwait(false);
        if (state is null)
            return new JobDiff(JobDiffStatus.NotFound, null);
        if (!state.IsTerminal)
            return new JobDiff(JobDiffStatus.NotFinished, null);
        if (state.IntegrationBranch is not { } branch
            || !await worktrees.BranchExistsAsync(state.RepoPath, branch, ct).ConfigureAwait(false))
            return new JobDiff(JobDiffStatus.NoIntegration, null);
        return new JobDiff(JobDiffStatus.Ok, await worktrees.DiffAsync(state.RepoPath, state.BaseCommit, branch, ct).ConfigureAwait(false));
    }

    /// <summary>Deletes the integration branch and the subtask branches of a finished job. Never touches the user's branch.</summary>
    public async Task<JobDiscardResult> DiscardAsync(string jobId, CancellationToken ct = default)
    {
        var state = await GetAsync(jobId, ct).ConfigureAwait(false);
        if (state is null)
            return new JobDiscardResult(JobDiscardStatus.NotFound, []);
        if (!state.IsTerminal)
            return new JobDiscardResult(JobDiscardStatus.NotFinished, []);

        var branches = new List<string>();
        if (state.IntegrationBranch is { } integration)
            branches.Add(integration);
        foreach (var s in state.Subtasks)
        {
            var name = JobScheduler.BranchName(jobId, s.Id);
            if (!branches.Contains(name))
                branches.Add(name);
        }

        var deleted = new List<string>();
        foreach (var branch in branches)
        {
            if (!await worktrees.BranchExistsAsync(state.RepoPath, branch, ct).ConfigureAwait(false))
                continue;
            await worktrees.DeleteBranchAsync(state.RepoPath, branch, ct).ConfigureAwait(false);
            deleted.Add(branch);
        }
        return new JobDiscardResult(JobDiscardStatus.Ok, deleted);
    }

    public async Task<CancelOutcome> CancelAsync(string jobId, CancellationToken ct = default)
    {
        var state = await GetAsync(jobId, ct).ConfigureAwait(false);
        if (state is null)
            return CancelOutcome.NotFound;
        if (state.IsTerminal)
            return CancelOutcome.AlreadyFinished;

        if (host.Cancel(jobId))
            return CancelOutcome.CancellationRequested;

        if ((await GetAsync(jobId, ct).ConfigureAwait(false))!.IsTerminal)
            return CancelOutcome.AlreadyFinished; // finished between our read and the cancel

        // Not running here (orphaned): nothing will write the end of this job, so record it directly.
        var completed = state.Subtasks.Where(s => s.Status == SubtaskStatus.Succeeded).Select(s => s.Id).ToList();
        await store.AppendAsync(jobId, JobEventTypes.JobCancelled, new JobCancelled("Cancelled before start.", completed),
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        return CancelOutcome.Cancelled;
    }
}
