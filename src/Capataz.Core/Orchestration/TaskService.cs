using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Tasks;
using Capataz.Core.Workers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Orchestration;

public sealed record CreateTaskRequest(
    string? RepoPath,
    string? Prompt,
    string? Worker,
    string? TestCommand,
    int? TimeoutSeconds,
    string? BaseRef,
    string? Model = null,
    string? Effort = null);

public sealed class TaskValidationException(IDictionary<string, string[]> errors)
    : Exception("The task request is invalid.")
{
    public IDictionary<string, string[]> Errors { get; } = errors;
}

public enum CancelOutcome
{
    NotFound,
    AlreadyFinished,
    Cancelled,
    CancellationRequested,
}

public abstract record DiffOutcome
{
    public sealed record NotFound : DiffOutcome;
    public sealed record NoChanges(string Reason) : DiffOutcome;
    public sealed record Ok(string BaseCommit, string Commit, string Diff) : DiffOutcome;
}

/// <summary>Application service behind the HTTP API.</summary>
public sealed class TaskService(
    IEventStore store,
    TaskQueue queue,
    WorkerRegistry workers,
    WorktreeManager worktrees,
    IBudgetGuard budget,
    IOptions<CapatazOptions> options)
{
    public const int MaxTimeoutSeconds = 24 * 60 * 60;

    public async Task<TaskState> CreateAsync(CreateTaskRequest request, CancellationToken ct = default)
    {
        var errors = new Dictionary<string, string[]>();
        void Error(string field, string message) => errors[field] = [message];

        if (string.IsNullOrWhiteSpace(request.Prompt))
            Error("prompt", "A prompt is required.");
        if (string.IsNullOrWhiteSpace(request.TestCommand))
            Error("testCommand", "A test command is required.");
        if (string.IsNullOrWhiteSpace(request.Worker))
            Error("worker", "A worker is required.");
        else if (workers.Find(request.Worker) is null)
            Error("worker", $"Unknown worker '{request.Worker}'. Available: {string.Join(", ", workers.Names.Order())}.");
        // An omitted value takes the subtask time limit, brought into the accepted range; a sent value is only validated.
        var timeout = request.TimeoutSeconds
            ?? Math.Clamp((options?.Value ?? new CapatazOptions()).SubtaskTimeoutSeconds, 1, MaxTimeoutSeconds);
        if (timeout < 1 || timeout > MaxTimeoutSeconds)
            Error("timeoutSeconds", $"timeoutSeconds must be between 1 and {MaxTimeoutSeconds}.");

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
            throw new TaskValidationException(errors);

        // The worker is an explicit choice, so a swap does not apply: an exhausted budget refuses the task.
        if (budget is not null)
        {
            var workerName = workers.Find(request.Worker!)!.Name;
            var decision = await budget.CheckWorkerAsync(workerName, [workerName], null, null, false, ct).ConfigureAwait(false);
            if (decision.Action == BudgetAction.Refuse)
                throw new TaskValidationException(new Dictionary<string, string[]> { ["budget"] = [decision.Reason ?? "budget_exceeded"] });
        }

        var taskId = Guid.CreateVersion7().ToString("N");
        var created = await store.AppendAsync(taskId, EventTypes.TaskCreated, new TaskCreated(
            repoRoot!,
            request.Prompt!,
            workers.Find(request.Worker!)!.Name,
            request.TestCommand!,
            timeout,
            baseRef,
            baseCommit!,
            Model: string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim(),
            Effort: string.IsNullOrWhiteSpace(request.Effort) ? null : request.Effort.Trim()), ct).ConfigureAwait(false);
        queue.Enqueue(taskId);
        return TaskProjection.Fold([created])!;
    }

    public async Task<TaskState?> GetAsync(string taskId, CancellationToken ct = default) =>
        TaskProjection.Fold(await store.ReadAsync(taskId, 0, ct).ConfigureAwait(false));

    public async Task<CancelOutcome> CancelAsync(string taskId, CancellationToken ct = default)
    {
        var state = await GetAsync(taskId, ct).ConfigureAwait(false);
        if (state is null)
            return CancelOutcome.NotFound;
        if (state.IsTerminal)
            return CancelOutcome.AlreadyFinished;

        switch (queue.TryCancel(taskId))
        {
            case QueueCancelResult.CancellationRequested:
                return CancelOutcome.CancellationRequested;
            case QueueCancelResult.NotTracked when (await GetAsync(taskId, ct).ConfigureAwait(false))!.IsTerminal:
                return CancelOutcome.AlreadyFinished; // finished between our read and the cancel
            default:
                // Still queued (or orphaned): nothing runs, so record the cancellation directly.
                await store.AppendAsync(taskId, EventTypes.TaskCancelled, new TaskCancelled("Cancelled before start."), CancellationToken.None).ConfigureAwait(false);
                return CancelOutcome.Cancelled;
        }
    }

    public async Task<DiffOutcome> GetDiffAsync(string taskId, CancellationToken ct = default)
    {
        var state = await GetAsync(taskId, ct).ConfigureAwait(false);
        if (state is null)
            return new DiffOutcome.NotFound();
        if (state.Changes is null)
            return new DiffOutcome.NoChanges(state.IsTerminal
                ? $"The task ended without committed changes ({state.Summary})."
                : "The worker has not committed changes yet.");
        var diff = await worktrees.DiffAsync(state.RepoPath, state.BaseCommit, state.Changes.Commit, ct).ConfigureAwait(false);
        return new DiffOutcome.Ok(state.BaseCommit, state.Changes.Commit, diff);
    }
}

/// <summary>
/// Applies migrations and recovers what a previous run left unfinished: direct tasks still queued are enqueued again,
/// the other unfinished tasks and jobs are failed as interrupted.
/// </summary>
public sealed class CapatazInitializer(
    IDbContextFactory<CapatazDbContext> dbFactory,
    IEventStore store,
    TaskQueue queue,
    WorktreeManager worktrees,
    DataPaths paths,
    ILogger<CapatazInitializer> logger)
{
    public const string InterruptedReason = "interrupted";

    private readonly List<string> _interruptedJobIds = [];

    /// <summary>Job ids marked as interrupted during <see cref="InitializeAsync"/>.</summary>
    public IReadOnlyList<string> InterruptedJobIds => _interruptedJobIds;

    private readonly List<string> _deferredJobIds = [];

    /// <summary>Deferrable jobs found still waiting during <see cref="InitializeAsync"/>; they are not failed.</summary>
    public IReadOnlyList<string> DeferredJobIds => _deferredJobIds;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        _interruptedJobIds.Clear();
        _deferredJobIds.Clear();
        await using (var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            await DatabaseBackup.BackupIfPendingAsync(db, paths.DatabasePath, paths.Root, DatabaseBackup.CurrentVersion(), ct).ConfigureAwait(false);
            await db.Database.MigrateAsync(ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct).ConfigureAwait(false);
        }

        var repos = new HashSet<string>(await store.ListRepoPathsAsync(ct).ConfigureAwait(false), StringComparer.OrdinalIgnoreCase);
        repos.RemoveWhere(string.IsNullOrWhiteSpace);
        foreach (var taskId in await store.ListUnfinishedTaskIdsAsync(ct).ConfigureAwait(false))
        {
            var state = TaskProjection.Fold(await store.ReadAsync(taskId, 0, ct).ConfigureAwait(false));
            if (state is null || state.IsTerminal)
                continue;

            // A direct task that never started only goes back to the queue; nothing is written to its log.
            // A job's subtask is not enqueued: its job is failed below.
            if (state.Status == CapatazTaskStatus.Queued && state.SubtaskId is null)
            {
                queue.Enqueue(taskId);
                logger.LogInformation("Task {TaskId} was queued at startup and is enqueued again", taskId);
                continue;
            }

            foreach (var path in new[] { paths.TaskWorktree(taskId), paths.VerifyWorktree(taskId) })
            {
                try
                {
                    if (Directory.Exists(path))
                        await worktrees.RemoveWorktreeAsync(state.RepoPath, path, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not clean worktree {Path} of interrupted task {TaskId}", path, taskId);
                }
            }

            await store.AppendAsync(taskId, EventTypes.TaskFailed, new TaskFailed(InterruptedReason, FailureCategoryClassifier.Classify(InterruptedReason)), ct).ConfigureAwait(false);
            logger.LogInformation("Task {TaskId} was in progress at startup and is now failed (interrupted)", taskId);
        }

        // Jobs last: their subtasks' tasks were just closed above.
        foreach (var jobId in await store.ListUnfinishedJobIdsAsync(ct).ConfigureAwait(false))
        {
            var job = JobProjection.Fold(await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false), DateTimeOffset.UtcNow);
            if (job.IsTerminal)
                continue;
            if (job.Deferred)
            {
                _deferredJobIds.Add(jobId);
                continue;
            }

            var completed = job.Subtasks.Where(s => s.Status == SubtaskStatus.Succeeded).Select(s => s.Id).ToList();
            await store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(InterruptedReason, completed, null, null, FailureCategoryClassifier.Classify(InterruptedReason)),
                new EventScope(jobId, null), ct).ConfigureAwait(false);
            _interruptedJobIds.Add(jobId);
            logger.LogInformation("Job {JobId} was in progress at startup and is now failed (interrupted)", jobId);
        }

        // An interrupted `git worktree add` leaves a locked entry whose directory is gone; prune skips it until unlocked.
        foreach (var repo in repos)
        {
            try
            {
                if (Directory.Exists(repo))
                    await worktrees.RemoveStaleLocksAsync(repo, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not remove stale worktree locks in {Repo}", repo);
            }
        }
    }
}
