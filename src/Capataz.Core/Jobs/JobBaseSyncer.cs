using System.Collections.Concurrent;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Kinds;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

public static class SyncStatuses
{
    public const string Ok = "ok";
    public const string AlreadyUpToDate = "already_up_to_date";
    public const string AlreadySyncing = "already_syncing";
    public const string NotFound = "not_found";
    public const string NotSyncable = "not_syncable";
    public const string Failed = "failed";
}

public sealed record JobBaseSyncResult(
    string Status,
    string? BaseCommit,
    string? IntegrationCommit,
    bool Repaired,
    string? Reason = null);

public enum JobBaseSyncStartStatus { Started, NotFound, Running, AlreadySyncing }

public sealed record JobBaseSyncStart(JobBaseSyncStartStatus Status);

/// <summary>
/// Mini-refinery: merges the repository's current HEAD into a completed job's integration branch,
/// re-verifies tests, and delegates conflicts or test failures to <see cref="IRepairEngine"/>.
/// <see cref="StartAsync"/> runs it in the background (job.sync.started, then job.synced); when
/// <paramref name="rawVerifier"/> and <paramref name="hub"/> are given, the verification streams its output live
/// (verify.output, as a task of the job).
/// </summary>
public sealed class JobBaseSyncer(
    IEventStore store,
    WorktreeManager worktrees,
    JobVerifier verifier,
    IRepairEngine repair,
    DataPaths paths,
    IOptions<CapatazOptions> options,
    Verifier rawVerifier,
    TaskEventHub hub,
    IKindRegistry kinds,
    TimeProvider time,
    ILogger<JobBaseSyncer> log)
{
    private readonly ConcurrentDictionary<string, byte> _running = new();

    /// <summary>
    /// Starts the sync of a job in the background and returns at once: job.sync.started is already written when this
    /// returns. The sync ends with job.synced (also when it did not sync, with the reason).
    /// </summary>
    public async Task<JobBaseSyncStart> StartAsync(string jobId, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (events.Count == 0 || events[0].Type is not (JobEventTypes.JobCreated or JobEventTypes.JobAccepted))
            return new JobBaseSyncStart(JobBaseSyncStartStatus.NotFound);

        var state = JobProjection.Fold(events, (time ?? TimeProvider.System).GetUtcNow());
        if (state.Status is JobStatus.Preparing or JobStatus.Planning or JobStatus.Running)
            return new JobBaseSyncStart(JobBaseSyncStartStatus.Running);
        // The log alone cannot say it: a "syncing" left by a stopped server must not block the job for good.
        if (!_running.TryAdd(jobId, 0))
            return new JobBaseSyncStart(JobBaseSyncStartStatus.AlreadySyncing);

        try
        {
            await store.AppendAsync(jobId, JobEventTypes.JobSyncStarted, new JobSyncStarted(),
                new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            _running.TryRemove(jobId, out _);
            throw;
        }

        _ = Task.Run(() => RunStartedAsync(jobId));
        return new JobBaseSyncStart(JobBaseSyncStartStatus.Started);
    }

    private async Task RunStartedAsync(string jobId)
    {
        try
        {
            JobBaseSyncResult result;
            try
            {
                result = await SyncBranchAsync(jobId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                log?.LogWarning(e, "Base sync of job {JobId} failed.", jobId);
                result = new JobBaseSyncResult(SyncStatuses.Failed, null, null, false, e.Message);
            }

            // A clean or repaired sync wrote job.synced itself; anything else must still end the "syncing" state.
            if (result.Status != SyncStatuses.Ok)
                await RecordUnsyncedAsync(jobId, result).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            log?.LogWarning(e, "Could not record the end of the base sync of job {JobId}.", jobId);
        }
        finally
        {
            _running.TryRemove(jobId, out _);
        }
    }

    /// <summary>Whether a sync of the job is under way: its branch may have a merge nothing verified yet.</summary>
    public bool IsSyncing(string jobId) => _running.ContainsKey(jobId);

    /// <summary>
    /// Runs the sync and answers when it ends; one at a time per job, <see cref="StartAsync"/> included: until the first ends,
    /// the base it merged may still leave the branch. Ends with job.synced as <see cref="StartAsync"/> does.
    /// </summary>
    public async Task<JobBaseSyncResult> SyncAsync(string jobId, CancellationToken ct = default)
    {
        if (!_running.TryAdd(jobId, 0))
            return new JobBaseSyncResult(SyncStatuses.AlreadySyncing, null, null, false, $"Job '{jobId}' is already syncing with base.");
        try
        {
            JobBaseSyncResult result;
            try
            {
                result = await SyncBranchAsync(jobId, ct).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                await TryRecordAsync(new JobBaseSyncResult(SyncStatuses.Failed, null, null, false, e.Message)).ConfigureAwait(false);
                throw;
            }
            // Refused before anything was tried (the job may still be running): there is no sync to record.
            if (result.Status is SyncStatuses.Failed or SyncStatuses.AlreadyUpToDate)
                await TryRecordAsync(result).ConfigureAwait(false);
            return result;
        }
        finally
        {
            _running.TryRemove(jobId, out _);
        }

        async Task TryRecordAsync(JobBaseSyncResult unsynced)
        {
            try
            {
                await RecordUnsyncedAsync(jobId, unsynced, onlyDelivered: true).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                log?.LogWarning(e, "Could not record the end of the base sync of job {JobId}.", jobId);
            }
        }
    }

    /// <param name="onlyDelivered">Records nothing for a job without a delivered commit, whose log has no "syncing" to end.</param>
    private async Task RecordUnsyncedAsync(string jobId, JobBaseSyncResult result, bool onlyDelivered = false)
    {
        var events = await store.ReadJobAsync(jobId, 0, CancellationToken.None).ConfigureAwait(false);
        if (onlyDelivered && events.Count == 0)
            return;
        var state = JobProjection.Fold(events, (time ?? TimeProvider.System).GetUtcNow());
        if (onlyDelivered && (state.Status != JobStatus.Completed || state.IntegrationCommit is null))
            return;
        var upToDate = result.Status == SyncStatuses.AlreadyUpToDate;
        var baseCommit = upToDate ? result.BaseCommit ?? state.BaseCommit : state.BaseCommit;
        var reason = upToDate ? SyncStatuses.AlreadyUpToDate : $"{result.Status}: {result.Reason}";
        await store.AppendAsync(jobId, JobEventTypes.JobSynced,
            new JobSynced("HEAD", baseCommit, state.IntegrationCommit ?? "", false, false, reason,
                await LeftoverChangedDeliveryAsync(state).ConfigureAwait(false)),
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// For a sync that did not deliver a commit: true when the branch is not where the job left it (it could not be put back, or
    /// somebody else moved it) and a delivered file is not the same there, since the merge takes the branch. Null when there is
    /// nothing to say.
    /// </summary>
    private async Task<bool?> LeftoverChangedDeliveryAsync(JobState state)
    {
        if (!JobKinds.CommitsOutputs(state.Kind) || state.IntegrationBranch is not { } branch || state.IntegrationCommit is not { Length: > 0 } before)
            return null;
        try
        {
            var tip = await worktrees.BranchTipAsync(state.RepoPath, branch, CancellationToken.None).ConfigureAwait(false);
            if (tip is null || string.Equals(tip, before, StringComparison.OrdinalIgnoreCase))
                return null;
            return await DeliveryChangedAsync(state, tip, CancellationToken.None).ConfigureAwait(false) ? true : null;
        }
        catch (Exception e)
        {
            log?.LogWarning(e, "Could not compare branch {Branch} with what its job delivered.", branch);
            return null;
        }
    }

    private async Task<JobBaseSyncResult> SyncBranchAsync(string jobId, CancellationToken ct)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        // The log of a job may start with job.accepted: job.created is looked for anywhere.
        if (events.Count == 0 || !events.Any(e => e.Type == JobEventTypes.JobCreated))
            return new JobBaseSyncResult(SyncStatuses.NotFound, null, null, false, $"Job '{jobId}' not found.");

        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
        if (state.Status != JobStatus.Completed || state.Question || state.NoChanges || state.IntegrationBranch is not { } branch)
            return new JobBaseSyncResult(SyncStatuses.NotSyncable, state.BaseCommit, state.IntegrationCommit, false,
                "Only completed jobs with an integration branch can be synced with base.");

        if (!await worktrees.BranchExistsAsync(state.RepoPath, branch, ct).ConfigureAwait(false))
            return new JobBaseSyncResult(SyncStatuses.NotSyncable, state.BaseCommit, state.IntegrationCommit, false,
                $"Integration branch '{branch}' no longer exists.");

        var head = await worktrees.ResolveCommitAsync(state.RepoPath, "HEAD", ct).ConfigureAwait(false);
        if (head is null)
            return new JobBaseSyncResult(SyncStatuses.NotSyncable, state.BaseCommit, state.IntegrationCommit, false,
                "Could not resolve HEAD in repository.");

        if (string.Equals(head, state.BaseCommit, StringComparison.OrdinalIgnoreCase)
            || await worktrees.IsAncestorAsync(state.RepoPath, head, branch, ct).ConfigureAwait(false))
        {
            return new JobBaseSyncResult(SyncStatuses.AlreadyUpToDate, head, state.IntegrationCommit, false,
                "Integration branch is already up to date with HEAD.");
        }

        // As while the job ran: a repair may write one of its outputs where git ignores them.
        using var outputs = JobRunner.CommitOutputs(worktrees, kinds, jobId, state.Kind, state.RepoPath);
        string? start = null;
        var trail = new BranchTrail("");
        var worktree = paths.TaskWorktree("sync-" + Guid.CreateVersion7().ToString("N"));
        var delivered = false;
        try
        {
            IReadOnlyList<string> conflicts;
            string? mergedCommit = null;
            try
            {
                await worktrees.CreateWorktreeOnBranchAsync(state.RepoPath, worktree, branch, ct).ConfigureAwait(false);
                start = await worktrees.ResolveCommitAsync(worktree, "HEAD", ct).ConfigureAwait(false);
                trail = new BranchTrail(start ?? "");
                conflicts = await worktrees.StartMergeAsync(worktree, head, ct).ConfigureAwait(false);
                if (conflicts.Count == 0)
                {
                    var shortHead = head[..Math.Min(7, head.Length)];
                    mergedCommit = await worktrees.CommitMergeAsync(worktree, $"capataz: sync base {shortHead}", ct).ConfigureAwait(false);
                    trail.Advance(start, mergedCommit);
                }
            }
            finally
            {
                // May fail with the merge already on the branch (a file held open).
                await worktrees.RemoveWorktreeAsync(state.RepoPath, worktree, CancellationToken.None).ConfigureAwait(false);
            }

            var result = await DeliverAsync(jobId, state, branch, head, conflicts, mergedCommit, trail, ct).ConfigureAwait(false);
            delivered = result.Status == SyncStatuses.Ok;
            return result;
        }
        finally
        {
            if (!delivered && start is not null)
                await PutBackAsync(jobId, state.RepoPath, branch, start, trail.Tip, worktree).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Takes a failed sync off the branch: otherwise the merge would deliver what did not pass, and the next sync would find the
    /// base already there. Only while the branch is at <paramref name="written"/>, the last commit this sync left, and nobody
    /// has it checked out but <paramref name="worktree"/>, the sync's own when it could not be removed: a commit of anybody else stays.
    /// </summary>
    private async Task PutBackAsync(string jobId, string repo, string branch, string start, string written, string worktree)
    {
        if (string.Equals(start, written, StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            if (await worktrees.IsCheckedOutAsync(repo, branch, worktree, CancellationToken.None).ConfigureAwait(false)
                || !await worktrees.TryMoveBranchAsync(repo, branch, start, written, CancellationToken.None).ConfigureAwait(false))
                log?.LogWarning("The failed base sync of job {JobId} stays on {Branch}: it was moved or checked out meanwhile.", jobId, branch);
        }
        catch (Exception e)
        {
            log?.LogWarning(e, "Could not take the failed base sync of job {JobId} off {Branch}.", jobId, branch);
        }
    }

    /// <summary>Repairs the conflicts, or tests the clean merge (<paramref name="mergedCommit"/>) and repairs it, and records the sync.</summary>
    private async Task<JobBaseSyncResult> DeliverAsync(
        string jobId, JobState state, string branch, string head, IReadOnlyList<string> conflicts, string? mergedCommit,
        BranchTrail trail, CancellationToken ct)
    {
        var scope = new EventScope(jobId, null);
        if (conflicts.Count > 0)
        {
            var repaired = await repair.RepairAsync(
                new RepairRequest(
                    jobId, null, RepairKind.IntegrationConflict, state.RepoPath, branch, state.Prompt,
                    WorkerForRepair(state), state.TestCommand ?? "", [], [], conflicts, head, Trail: trail),
                null, ct).ConfigureAwait(false);

            if (!repaired.Succeeded || repaired.Commit is null)
                return new JobBaseSyncResult(SyncStatuses.Failed, state.BaseCommit, state.IntegrationCommit, false,
                    repaired.Cause ?? repaired.Reason ?? "Failed to resolve merge conflicts with HEAD.");

            await store.AppendAsync(jobId, JobEventTypes.JobSynced,
                new JobSynced("HEAD", head, repaired.Commit, true, !string.IsNullOrWhiteSpace(state.TestCommand), "conflict_resolved"),
                scope, CancellationToken.None).ConfigureAwait(false);
            return new JobBaseSyncResult(SyncStatuses.Ok, head, repaired.Commit, true, "Synced with base after resolving conflicts.");
        }

        var finalCommit = mergedCommit!;
        var wasRepaired = false;
        if (!string.IsNullOrWhiteSpace(state.TestCommand))
        {
            var check = await VerifyAsync(jobId, state.RepoPath, finalCommit, state.TestCommand, ct, state.BaseCommit).ConfigureAwait(false);
            if (!check.Passed)
            {
                var repaired = await repair.RepairAsync(
                    new RepairRequest(
                        jobId, null, RepairKind.IntegrationTest, state.RepoPath, branch, state.Prompt,
                        WorkerForRepair(state), state.TestCommand, [], check.OutputTail, [], null, Trail: trail),
                    null, ct).ConfigureAwait(false);
                if (!repaired.Succeeded || repaired.Commit is null)
                    return new JobBaseSyncResult(SyncStatuses.Failed, state.BaseCommit, state.IntegrationCommit, false,
                        repaired.Cause ?? repaired.Reason ?? "Tests failed after syncing with HEAD.");
                finalCommit = repaired.Commit;
                wasRepaired = true;
            }
        }

        bool? deliveryChanged = JobKinds.CommitsOutputs(state.Kind) && !wasRepaired
            ? await DeliveryChangedAsync(state, finalCommit, ct).ConfigureAwait(false)
            : null;
        await store.AppendAsync(jobId, JobEventTypes.JobSynced,
            new JobSynced("HEAD", head, finalCommit, wasRepaired, !string.IsNullOrWhiteSpace(state.TestCommand),
                wasRepaired ? "test_repaired" : "clean", deliveryChanged),
            scope, CancellationToken.None).ConfigureAwait(false);
        return new JobBaseSyncResult(SyncStatuses.Ok, head, finalCommit, wasRepaired,
            wasRepaired ? "Synced with base after repairing tests." : "Synced cleanly with base.");
    }

    /// <summary>Whether a file the job added, changed or deleted is not the same in <paramref name="synced"/>.</summary>
    private async Task<bool> DeliveryChangedAsync(JobState state, string synced, CancellationToken ct)
    {
        if (state.IntegrationCommit is not { Length: > 0 } before)
            return true;
        var delivered = await worktrees.ChangedFilesAsync(state.RepoPath, state.BaseCommit, before, ct).ConfigureAwait(false);
        var changed = await worktrees.ChangedFilesAsync(state.RepoPath, before, synced, ct).ConfigureAwait(false);
        return delivered.Intersect(changed, StringComparer.Ordinal).Any();
    }

    /// <summary>
    /// Same as <see cref="JobVerifier.VerifyAsync"/> (same events, same worktree), plus the live verify.output of the
    /// command when this syncer has the raw verifier and the hub.
    /// </summary>
    private async Task<VerificationResult> VerifyAsync(string jobId, string repoPath, string commit, string testCommand, CancellationToken ct, string? baseCommit = null)
    {
        if (rawVerifier is null || hub is null)
            return await verifier.VerifyAsync(jobId, repoPath, commit, testCommand, ct, baseCommit: baseCommit).ConfigureAwait(false);

        var clock = time ?? TimeProvider.System;
        var repairOptions = options.Value.Repair;
        var scope = new EventScope(jobId, null);
        await store.AppendAsync(jobId, JobEventTypes.JobVerifyStarted, new JobVerifyStarted(testCommand, commit), scope, CancellationToken.None)
            .ConfigureAwait(false);

        var verifyPath = paths.VerifyWorktree($"job-{jobId[^Math.Min(8, jobId.Length)..]}");
        var result = await rawVerifier.VerifyAsync(
            repoPath, commit, verifyPath, testCommand,
            TimeSpan.FromSeconds(repairOptions.JobVerifyTimeoutSeconds),
            line =>
            {
                hub.Publish(StreamEvent.Transient(jobId, EventTypes.VerifyOutput, clock.GetUtcNow(), new
                {
                    stream = line.Stream == OutputStream.StdOut ? "stdout" : "stderr",
                    line = line.Text,
                }, jobId));
                return ValueTask.CompletedTask;
            },
            ct).ConfigureAwait(false);

        var tail = repairOptions.OutputTailLines > 0 ? result.OutputTail.TakeLast(repairOptions.OutputTailLines).ToArray() : [];
        result = result with { OutputTail = tail };
        await store.AppendAsync(jobId, JobEventTypes.JobVerifyFinished,
            new JobVerifyFinished(result.Passed, result.ExitCode, result.TimedOut, tail), scope, CancellationToken.None)
            .ConfigureAwait(false);
        return result;
    }

    private string WorkerForRepair(JobState state) =>
        !string.IsNullOrWhiteSpace(options.Value.Repair.Rung1Worker) ? options.Value.Repair.Rung1Worker!
        : state.Decision?.Worker is { Length: > 0 } w ? w
        : state.Subtasks.Select(s => s.Worker).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
        ?? state.AllowedWorkers.FirstOrDefault()
        ?? "dsh";
}
