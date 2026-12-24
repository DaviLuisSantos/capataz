using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Persistence;
using Capataz.Core.Verification;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Jobs;

/// <param name="Conflict">The merge conflicted and nobody could repair it: the branch of the lane does not have the subtask.</param>
/// <param name="Files">The files of that conflict.</param>
/// <param name="With">The subtasks already merged that had changed them.</param>
/// <param name="Detail">Why the repair stopped.</param>
public sealed record LaneMerge(bool Conflict, IReadOnlyList<string> Files, IReadOnlyList<string> With, string? Detail = null);

/// <param name="Commit">What the subtask starts from.</param>
/// <param name="Missing">The dependencies whose branches that commit does not have.</param>
public sealed record LaneStart(string Commit, IReadOnlyList<string> Missing);

/// <summary>
/// Merges each subtask of a job into one branch as soon as it ends, one at a time, so a conflict or a broken build shows up while
/// the others still run. The build is checked in the background: a check covers every merge that arrived during the one before.
/// The whole test command stays for the end of the job. A lane that cannot work leaves everything to the integration at the end.
/// </summary>
/// <param name="check">Compiles a commit; null when the job has no command for it.</param>
public sealed class MergeLane(
    string jobId, JobCreated job, IEventStore store, IRepairEngine repairEngine, WorktreeManager worktrees, DataPaths paths,
    Func<string, CancellationToken, Task<VerificationResult>>? check, ILogger logger) : IAsyncDisposable
{
    private sealed record Merge(string SubtaskId, string Title, string Goal, string Worker, IReadOnlyList<string> Files, string Commit, bool Repaired);

    private readonly IntegrationRepair _repairs = new(repairEngine, worktrees, logger);
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    // Written under the turn, read by the check: under the lock.
    private readonly object _gate = new();
    private readonly List<Merge> _merges = [];
    private string? _tip;
    private string _good = job.BaseCommit;
    private int _checked;
    private bool _broken;
    private bool _off;
    private Task _checking = Task.CompletedTask;

    public static string BranchName(string jobId) => $"{JobIntegrator.BranchPrefix(jobId)}lane";

    /// <summary>The last commit of the lane; null when it merged nothing or cannot work.</summary>
    public string? Tip
    {
        get { lock (_gate) return _off || _merges.Count == 0 ? null : _tip; }
    }

    /// <summary>
    /// Starts from the merges an interrupted run recorded, up to the first whose subtask will run again, and merges what is missing.
    /// </summary>
    public async Task ResumeAsync(IReadOnlyList<(Subtask Subtask, string Branch)> succeeded, CancellationToken ct)
    {
        if (succeeded.Count == 0)
            return;
        var byId = succeeded.ToDictionary(s => s.Subtask.Id);
        var recorded = (await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false))
            .Where(e => e.Type == JobEventTypes.SubtaskIntegrated)
            .Select(e => e.GetPayload<SubtaskIntegrated>())
            .TakeWhile(m => byId.ContainsKey(m.SubtaskId))
            .ToList();
        // The last record may not have reached the repository.
        if (recorded.Count > 0 && await worktrees.ResolveCommitAsync(job.RepoPath, recorded[^1].Commit, ct).ConfigureAwait(false) is { } tip)
        {
            await worktrees.CreateBranchAsync(job.RepoPath, BranchName(jobId), tip, ct).ConfigureAwait(false);
            lock (_gate)
            {
                _tip = tip;
                foreach (var m in recorded)
                {
                    var s = byId[m.SubtaskId].Subtask;
                    _merges.Add(new Merge(s.Id, s.Title, s.Description, s.Worker, s.Files ?? [], m.Commit, m.Repaired));
                }
            }
            CheckBegins();
        }
        var kept = _merges.Select(m => m.SubtaskId).ToHashSet();
        foreach (var (subtask, branch) in succeeded.Where(s => !kept.Contains(s.Subtask.Id)))
            await MergeAsync(subtask, branch, subtask.Files ?? [], ct).ConfigureAwait(false);
    }

    /// <summary>Merges the branch of a subtask, after the ones asked before it. Never throws.</summary>
    /// <param name="files">What the subtask changed.</param>
    public async Task<LaneMerge> MergeAsync(Subtask subtask, string branch, IReadOnlyList<string> files, CancellationToken ct)
    {
        var done = new LaneMerge(false, [], []);
        try
        {
            await _turn.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return done;
        }
        try
        {
            if (_off)
                return done;
            var lane = BranchName(jobId);
            if (_tip is null)
            {
                await worktrees.CreateBranchAsync(job.RepoPath, lane, job.BaseCommit, ct).ConfigureAwait(false);
                lock (_gate)
                    _tip = job.BaseCommit;
            }

            var before = _tip;
            var (commit, conflicts) = await MergeBranchAsync(lane, before, branch, ct).ConfigureAwait(false);
            if (commit is null)
            {
                var others = _merges.Where(m => m.Files.Any(f => conflicts.Contains(f, StringComparer.OrdinalIgnoreCase))).ToList();
                var with = others.Select(m => m.SubtaskId).ToList();
                await NoticeAsync(new SwarmNotice(SwarmNotices.Conflict, subtask.Id, conflicts, with)).ConfigureAwait(false);
                var repair = await _repairs.RepairAsync(new RepairRequest(
                    jobId, null, RepairKind.IntegrationConflict, job.RepoPath, lane, job.Prompt, subtask.Worker, job.BuildCommand ?? "",
                    [], [], conflicts, branch, AllowedWorkers: job.AllowedWorkers, ForceClaude: job.ForceClaude,
                    Sides: [.. others.Select(m => new ConflictSide(m.Title, m.Goal, m.Worker)),
                        new ConflictSide(subtask.Title, subtask.Description, subtask.Worker)]), ct).ConfigureAwait(false);
                if (!IntegrationRepair.Succeeded(repair))
                {
                    if (ct.IsCancellationRequested)
                    {
                        TurnOff("the job stopped");
                        return done;
                    }
                    // Whatever a failed attempt left there is not of the subtasks merged before.
                    if (!await _repairs.RollBackAsync(job.RepoPath, lane, before, null).ConfigureAwait(false))
                        TurnOff("its branch could not be moved back");
                    return new LaneMerge(true, conflicts, with, repair.LastReason ?? repair.Cause);
                }
                commit = repair.Commit!;
            }

            lock (_gate)
            {
                _tip = commit;
                _merges.Add(new Merge(subtask.Id, subtask.Title, subtask.Description, subtask.Worker, files, commit, conflicts.Count > 0));
            }
            await store.AppendAsync(jobId, JobEventTypes.SubtaskIntegrated, new SubtaskIntegrated(subtask.Id, commit, conflicts.Count > 0),
                new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
            CheckBegins();
            return done;
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                logger.LogWarning(ex, "Job {JobId}: the subtask {SubtaskId} is left for the integration at the end", jobId, subtask.Id);
            TurnOff(ex.Message);
            return done;
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>
    /// What a subtask that did not start yet starts from: the last commit that compiled, unless a conflict with one of its
    /// dependencies was repaired after it. The branches alone would conflict again.
    /// </summary>
    /// <param name="dependencies">Every subtask it depends on, directly or not.</param>
    public LaneStart StartOf(IReadOnlyList<string> dependencies)
    {
        lock (_gate)
        {
            if (_off || _merges.Count == 0)
                return new LaneStart(job.BaseCommit, dependencies);
            var good = _merges.FindIndex(m => m.Commit == _good);
            var missing = dependencies.Where(d => _merges.FindIndex(m => m.SubtaskId == d) is var at && (at < 0 || at > good)).ToList();
            if (!_merges.Skip(good + 1).Any(m => m.Repaired && missing.Contains(m.SubtaskId)))
                return new LaneStart(_good, missing);
            var last = _merges.FindLastIndex(m => missing.Contains(m.SubtaskId));
            return new LaneStart(_merges[last].Commit, [.. missing.Where(d => _merges.All(m => m.SubtaskId != d))]);
        }
    }

    /// <summary>Waits for the check that is running, if any.</summary>
    public Task CheckedAsync()
    {
        lock (_gate)
            return _checking;
    }

    /// <summary>The merged commit, or the files in conflict; the branch only moves with a commit.</summary>
    private async Task<(string? Commit, IReadOnlyList<string> Conflicts)> MergeBranchAsync(string lane, string head, string branch, CancellationToken ct)
    {
        var message = $"Merge {branch} into {lane}";
        try
        {
            if (await worktrees.MergeInMemoryAsync(job.RepoPath, head, branch, message, ct).ConfigureAwait(false) is { } merged)
            {
                if (!await worktrees.TryMoveBranchAsync(job.RepoPath, lane, merged, head, ct).ConfigureAwait(false))
                    throw new InvalidOperationException($"The branch {lane} is not at {head}.");
                return (merged, []);
            }
        }
        catch (GitException)
        {
            // This git cannot merge without a worktree.
        }

        // The merge drivers only run in a worktree, and may settle it.
        var path = Path.Combine(paths.WorktreesDirectory, $"lane-{jobId[^Math.Min(8, jobId.Length)..]}");
        if (Directory.Exists(path))
            await worktrees.RemoveWorktreeAsync(job.RepoPath, path, CancellationToken.None).ConfigureAwait(false);
        await worktrees.CreateWorktreeOnBranchAsync(job.RepoPath, path, lane, ct).ConfigureAwait(false);
        try
        {
            var conflicts = await worktrees.StartMergeAsync(path, branch, ct).ConfigureAwait(false);
            return conflicts.Count > 0
                ? (null, conflicts)
                : (await worktrees.CommitMergeAsync(path, message, ct).ConfigureAwait(false), []);
        }
        finally
        {
            await worktrees.RemoveWorktreeAsync(job.RepoPath, path, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private void TurnOff(string reason)
    {
        lock (_gate)
            _off = true;
        logger.LogInformation("Job {JobId}: its subtasks are merged only at the end: {Reason}", jobId, reason);
    }

    private void CheckBegins()
    {
        lock (_gate)
        {
            if (check is null)
            {
                _good = _tip!;
                _checked = _merges.Count;
            }
            else if (_checking.IsCompleted)
            {
                _checking = Task.Run(CheckAsync);
            }
        }
    }

    private async Task CheckAsync()
    {
        try
        {
            while (true)
            {
                List<Merge> batch;
                lock (_gate)
                {
                    batch = _merges.Skip(_checked).ToList();
                    if (batch.Count == 0 || _off)
                    {
                        // Set here, under the lock: a merge that arrives now starts a check of its own.
                        _checking = Task.CompletedTask;
                        return;
                    }
                }
                var result = await check!(batch[^1].Commit, _stop.Token).ConfigureAwait(false);
                if (result.Cancelled)
                    return;
                if (result.Passed)
                {
                    Advance(batch[^1].Commit, batch.Count, broken: false);
                    continue;
                }
                // Until a merge brings the missing part, every check fails for the reason already told.
                if (_broken)
                {
                    Advance(null, batch.Count, broken: true);
                    continue;
                }
                var culprit = batch[^1];
                foreach (var merge in batch.SkipLast(1))
                {
                    var one = await check(merge.Commit, _stop.Token).ConfigureAwait(false);
                    if (one.Cancelled)
                        return;
                    if (!one.Passed)
                    {
                        (culprit, result) = (merge, one);
                        break;
                    }
                    Advance(merge.Commit, 0, broken: false);
                }
                await NoticeAsync(new SwarmNotice(
                    SwarmNotices.BuildBroken, culprit.SubtaskId, culprit.Files, Output: [.. result.OutputTail.TakeLast(20)])).ConfigureAwait(false);
                Advance(null, batch.Count, broken: true);
            }
        }
        catch (Exception ex)
        {
            if (!_stop.IsCancellationRequested)
                logger.LogWarning(ex, "Job {JobId}: the merged subtasks could not be compiled", jobId);
        }

        void Advance(string? good, int count, bool broken)
        {
            lock (_gate)
            {
                _good = good ?? _good;
                _checked += count;
                _broken = broken;
            }
        }
    }

    private Task NoticeAsync(SwarmNotice notice) =>
        store.AppendAsync(jobId, JobEventTypes.SwarmNotice, notice, new EventScope(jobId, null), CancellationToken.None);

    /// <summary>
    /// Stops the check, as the end of the job makes its own, and deletes the branch: whoever needs a commit of it has its id,
    /// in <see cref="Tip"/> or in the events.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await CheckedAsync().ConfigureAwait(false);
        if (_tip is null)
            return;
        try
        {
            await worktrees.DeleteBranchAsync(job.RepoPath, BranchName(jobId), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Job {JobId}: the branch {Branch} was not deleted", jobId, BranchName(jobId));
        }
    }
}
