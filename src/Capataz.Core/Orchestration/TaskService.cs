using System.Globalization;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Tasks;
using Capataz.Core.Workers;
using Microsoft.Data.Sqlite;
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
        else if (LocalGitIntent.Refusal(request.Prompt) is { } refusal)
            Error("prompt", refusal);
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
    TimeProvider time,
    ILogger<CapatazInitializer> logger)
{
    public const string InterruptedReason = "interrupted";

    /// <summary>How far back a clean shutdown is looked for when nothing tells when the server started before.</summary>
    private static readonly TimeSpan UnknownStartWindow = TimeSpan.FromHours(24);

    /// <summary>How long after its interruption a job an earlier start did not bring back is still resumed by itself.</summary>
    private static readonly TimeSpan AutoResumeWindow = TimeSpan.FromHours(24);

    /// <summary>A job resumed this many times in a row without getting anywhere is left for a person.</summary>
    private const int MaxIdleResumes = 3;

    private readonly List<string> _interruptedJobIds = [];

    /// <summary>Job ids marked as interrupted during <see cref="InitializeAsync"/>.</summary>
    public IReadOnlyList<string> InterruptedJobIds => _interruptedJobIds;

    private readonly List<string> _deferredJobIds = [];

    /// <summary>Deferrable jobs found still waiting during <see cref="InitializeAsync"/>; they are not failed.</summary>
    public IReadOnlyList<string> DeferredJobIds => _deferredJobIds;

    private readonly List<string> _waitingJobIds = [];

    /// <summary>
    /// Jobs that waited for quota when the server stopped, by a crash or by a clean shutdown: they are failed as interrupted,
    /// and run again whatever <see cref="CapatazOptions.AutoResumeInterrupted"/> says.
    /// </summary>
    public IReadOnlyList<string> WaitingJobIds => _waitingJobIds;

    private readonly List<string> _stoppedJobIds = [];

    /// <summary>
    /// Jobs the clean shutdown of the previous run ended, running or still being prepared. Those of earlier runs are left out:
    /// they were not resumed at the start that followed them.
    /// </summary>
    public IReadOnlyList<string> StoppedJobIds => _stoppedJobIds;

    private readonly List<string> _autoResumeJobIds = [];

    /// <summary>
    /// What <see cref="CapatazOptions.AutoResumeInterrupted"/> brings back: the interrupted and stopped jobs of this start,
    /// and those of the last 24 hours that an earlier start left behind (a recovery cut short, a resume that failed). Never
    /// one a person paused or cancelled, nor one already resumed 3 times in a row without progress.
    /// </summary>
    public IReadOnlyList<string> AutoResumeJobIds => _autoResumeJobIds;

    /// <summary>At shutdown: what is in the log goes into the database file, so the next start finds one whole file. Best effort.</summary>
    public async Task CheckpointAsync(CancellationToken ct = default)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE);", ct).ConfigureAwait(false);
            SqliteConnection.ClearPool((SqliteConnection)db.Database.GetDbConnection());
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not checkpoint the database at shutdown");
        }
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        _interruptedJobIds.Clear();
        _deferredJobIds.Clear();
        _waitingJobIds.Clear();
        _stoppedJobIds.Clear();
        _autoResumeJobIds.Clear();
        var startedAt = time.GetUtcNow();
        await using (var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            // A new database has nothing to check, and its file must not exist before the first migration.
            if (File.Exists(paths.DatabasePath) && new FileInfo(paths.DatabasePath).Length > 0)
            {
                await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
                await DatabaseHealth.EnsureAsync((SqliteConnection)db.Database.GetDbConnection(), paths.DatabasePath, paths.Root, logger, ct)
                    .ConfigureAwait(false);
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct).ConfigureAwait(false);
            }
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

        _waitingJobIds.AddRange(await StoppedWaitingAsync(ct).ConfigureAwait(false));
        _stoppedJobIds.AddRange(await StoppedSinceAsync(
            await PreviousStartAsync(ct).ConfigureAwait(false) ?? startedAt - UnknownStartWindow, ct).ConfigureAwait(false));

        // Jobs last: their subtasks' tasks were just closed above.
        foreach (var jobId in await store.ListUnfinishedJobIdsAsync(ct).ConfigureAwait(false))
        {
            var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
            var job = JobProjection.Fold(events, DateTimeOffset.UtcNow);
            if (job.IsTerminal)
                continue;
            var completed = job.Subtasks.Where(s => s.Status == SubtaskStatus.Succeeded).Select(s => s.Id).ToList();
            // The server stopped before a pause took effect: the job ends as the person asked, and does not come back by itself.
            if (PauseAsked(events))
            {
                await store.AppendAsync(jobId, JobEventTypes.JobCancelled, new JobCancelled(JobRunner.CancelledReason, completed),
                    new EventScope(jobId, null), ct).ConfigureAwait(false);
                logger.LogInformation("Job {JobId} had a pause requested and is now cancelled (paused)", jobId);
                continue;
            }
            if (job.Deferred)
            {
                _deferredJobIds.Add(jobId);
                continue;
            }

            await store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(InterruptedReason, completed, null, null, FailureCategoryClassifier.Classify(InterruptedReason)),
                new EventScope(jobId, null), ct).ConfigureAwait(false);
            _interruptedJobIds.Add(jobId);
            if (JobProjection.WaitsForQuota(job))
                _waitingJobIds.Add(jobId);
            logger.LogInformation("Job {JobId} was in progress at startup and is now failed (interrupted)", jobId);
        }

        // After the jobs of this start were closed, so they are read as they stand now.
        _autoResumeJobIds.AddRange(await AutoResumableAsync(startedAt - AutoResumeWindow, ct).ConfigureAwait(false));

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

        try
        {
            await File.WriteAllTextAsync(paths.LastStartFile, startedAt.ToString("O", CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not record the start of the server in {File}", paths.LastStartFile);
        }
    }

    /// <summary>When the server started before this time; null when that was not recorded or does not read.</summary>
    private async Task<DateTimeOffset?> PreviousStartAsync(CancellationToken ct)
    {
        try
        {
            return DateTimeOffset.TryParse(await File.ReadAllTextAsync(paths.LastStartFile, ct).ConfigureAwait(false),
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The jobs a clean shutdown ended since <paramref name="since"/>.</summary>
    private async Task<List<string>> StoppedSinceAsync(DateTimeOffset since, CancellationToken ct)
    {
        var ended = new List<string>();
        foreach (var reason in new[] { JobRunner.ShutdownReason, JobService.PreparingInterruptedReason })
            ended.AddRange((await store.FindByPayloadAsync(JobEventTypes.JobFailed, reason, since, int.MaxValue, ct).ConfigureAwait(false))
                .Select(e => e.TaskId));

        var found = new List<string>();
        foreach (var jobId in ended.Distinct())
        {
            if (JobProjection.StoppedByShutdown(await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false)))
                found.Add(jobId);
        }
        return found;
    }

    /// <summary>The jobs a clean shutdown ended while they waited for quota. Only the streams of jobs that ever waited are read.</summary>
    private async Task<List<string>> StoppedWaitingAsync(CancellationToken ct)
    {
        var stopped = await store.FindByPayloadAsync(
            JobEventTypes.JobFailed, JobRunner.ShutdownReason, DateTimeOffset.MinValue, int.MaxValue, ct).ConfigureAwait(false);
        if (stopped.Count == 0)
            return [];

        var waited = (await store.ReadByTypesAsync(
                [JobEventTypes.PlanWaiting, JobEventTypes.SubtaskWaiting], DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct).ConfigureAwait(false))
            .Select(e => e.TaskId)
            .ToHashSet();
        var found = new List<string>();
        foreach (var jobId in stopped.Select(e => e.TaskId).Distinct().Where(waited.Contains))
        {
            var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
            if (JobProjection.StoppedWaiting(events, DateTimeOffset.UtcNow) && !PauseAsked(events))
                found.Add(jobId);
        }
        return found;
    }

    /// <summary>The jobs of <see cref="AutoResumeJobIds"/>; an earlier interruption counts when it is not older than <paramref name="since"/>.</summary>
    private async Task<List<string>> AutoResumableAsync(DateTimeOffset since, CancellationToken ct)
    {
        // Every reason an interruption writes has this one in it; the stream says whether it is exactly one of them.
        var earlier = await store.FindByPayloadAsync(JobEventTypes.JobFailed, InterruptedReason, since, int.MaxValue, ct).ConfigureAwait(false);
        var found = new List<string>();
        foreach (var jobId in _interruptedJobIds.Concat(_stoppedJobIds).Concat(earlier.Select(e => e.TaskId)).Distinct())
        {
            if (ComesBack(await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false)))
                found.Add(jobId);
        }
        return found;
    }

    /// <summary>Whether an interruption is still how the job stands and it may be resumed without a person asking.</summary>
    private static bool ComesBack(IReadOnlyList<TaskEvent> jobEvents)
    {
        var end = jobEvents.LastOrDefault(e => JobEventTypes.IsTerminal(e.Type)
            || e.Type is JobEventTypes.JobResumed or JobEventTypes.PlanApproved or JobEventTypes.JobDiscarded);
        return end?.Type == JobEventTypes.JobFailed
            && end.GetPayload<JobFailed>().Reason is InterruptedReason or JobRunner.ShutdownReason or JobService.PreparingInterruptedReason
            && !PauseAsked(jobEvents)
            && IdleResumes(jobEvents) < MaxIdleResumes;
    }

    /// <summary>Whether a person asked to pause the job and it has not been started again since.</summary>
    private static bool PauseAsked(IReadOnlyList<TaskEvent> jobEvents) =>
        jobEvents.LastOrDefault(e => e.Type is JobEventTypes.JobPauseRequested or JobEventTypes.JobResumed or JobEventTypes.PlanApproved)
            ?.Type == JobEventTypes.JobPauseRequested;

    /// <summary>
    /// The resumes since the job last got somewhere: it was prepared, planned, finished a subtask or reached a wait for quota.
    /// </summary>
    private static int IdleResumes(IReadOnlyList<TaskEvent> jobEvents)
    {
        var resumes = 0;
        foreach (var e in jobEvents)
        {
            if (e.Type == JobEventTypes.JobResumed)
                resumes++;
            else if (e.Type is JobEventTypes.JobCreated or JobEventTypes.PlanCreated or JobEventTypes.PlanWaiting or JobEventTypes.SubtaskWaiting
                || (e.Type == EventTypes.TaskCompleted && e.GetPayload<TaskCompleted>().Approved))
                resumes = 0;
        }
        return resumes;
    }
}
