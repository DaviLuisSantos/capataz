using System.Collections.Concurrent;
using Capataz.Core.Events;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Jobs;

/// <summary>
/// Pauses a project and takes it back: what was running and was paused with it goes on, before the jobs that were asked for
/// meanwhile, one at a time (see <see cref="ProjectGate"/>).
/// </summary>
public sealed class ProjectPauses(
    IWorkspaceStore workspaces, ProjectGate gate, JobService jobs, JobRunnerHost host, IEventStore store, TimeProvider time,
    ILogger<ProjectPauses> logger)
{
    /// <summary>The source of job.pause.requested of a job paused with its project.</summary>
    public const string Source = "project";

    // Interrupted jobs the server would have resumed by itself, had their project not been paused.
    private readonly ConcurrentDictionary<string, bool> _interrupted = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _takingBack = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _stopping = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _changed = new(0);

    /// <param name="until">When it goes on by itself; null waits for a person.</param>
    /// <param name="pauseRunning">Pauses the running jobs too; otherwise they finish.</param>
    /// <returns>Null when the project does not exist.</returns>
    public async Task<WorkspaceDetail?> PauseAsync(
        string workspaceId, string? reason, DateTimeOffset? until, bool pauseRunning, CancellationToken ct = default)
    {
        var detail = await workspaces.SetPauseAsync(workspaceId,
            new WorkspacePause(time.GetUtcNow(), string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(), until), ct).ConfigureAwait(false);
        if (detail is null)
            return null;
        _changed.Release();
        gate.Changed();
        // From here on it is paused: a caller that gives up does not leave half of the jobs running.
        if (pauseRunning)
        {
            foreach (var jobId in host.RunningIds)
            {
                if (await jobs.GetAsync(jobId, CancellationToken.None).ConfigureAwait(false) is { IsTerminal: false, Deferred: false } job
                    && job.WorkspaceId == workspaceId)
                    await jobs.PauseAsync(jobId, Source, CancellationToken.None).ConfigureAwait(false);
            }
        }
        return detail;
    }

    /// <summary>Takes the project back. Null when it does not exist; one that is not paused stays as it is.</summary>
    public async Task<WorkspaceDetail?> ResumeAsync(string workspaceId, CancellationToken ct = default)
    {
        if (await workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false) is not { } before)
            return null;
        if (before.Workspace.Pause is null)
            return before;
        var detail = await workspaces.SetPauseAsync(workspaceId, null, ct).ConfigureAwait(false);
        gate.CountReactivation();
        // The jobs are taken back by the loop, which outlives this request.
        _changed.Release();
        return detail;
    }

    /// <summary>Whether the job has to wait for its project; it is then resumed when the project goes on.</summary>
    public async Task<bool> KeepForLaterAsync(string jobId, CancellationToken ct)
    {
        if (await jobs.GetAsync(jobId, ct).ConfigureAwait(false) is not { } job
            || !await gate.IsPausedAsync(job.WorkspaceId, ct).ConfigureAwait(false))
            return false;
        _interrupted[jobId] = true;
        return true;
    }

    /// <summary>Ends the pauses whose time came and takes back the jobs of every project that is not paused, until stopped.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var wait = TimeSpan.FromHours(1);
            try
            {
                if (await SweepAsync(ct).ConfigureAwait(false) is { } next)
                    wait = TimeSpan.FromTicks(Math.Clamp((next - time.GetUtcNow()).Ticks, 0, wait.Ticks));
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(e, "Could not look at the paused projects");
                wait = TimeSpan.FromMinutes(1);
            }

            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await Task.WhenAny(_changed.WaitAsync(timer.Token), Task.Delay(wait, time, timer.Token)).ConfigureAwait(false);
            await timer.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <returns>When the next pause ends; null when none has an end.</returns>
    private async Task<DateTimeOffset?> SweepAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var paused = new HashSet<string>(StringComparer.Ordinal);
        DateTimeOffset? next = null;
        foreach (var workspace in (await workspaces.ListAsync(includeArchived: true, ct).ConfigureAwait(false)).Select(w => w.Workspace))
        {
            if (workspace.IsPaused(now))
            {
                paused.Add(workspace.Id);
                if (workspace.Pause!.Until is { } until && (next is null || until < next))
                    next = until;
            }
            else if (workspace.Pause is not null)
            {
                await workspaces.SetPauseAsync(workspace.Id, null, ct).ConfigureAwait(false);
                gate.CountReactivation();
                logger.LogInformation("The pause of project {WorkspaceId} ended", workspace.Id);
            }
        }

        // In the line before the gate opens, so the jobs asked for during the pause do not pass in front of them.
        var asked = await store.ReadByTypesAsync([JobEventTypes.JobPauseRequested], DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct)
            .ConfigureAwait(false);
        foreach (var jobId in asked.GroupBy(e => e.TaskId).Where(g => g.Last().GetPayload<JobPauseRequested>().Source == Source)
                     .Select(g => g.Key).Union(_interrupted.Keys))
        {
            // Taken back before it had stopped: looked at again when it has.
            if (host.IsRunning(jobId))
            {
                if (_stopping.TryAdd(jobId, true))
                    _ = LookAgainAsync(jobId);
                continue;
            }
            if (await jobs.GetAsync(jobId, ct).ConfigureAwait(false) is { } job && Stopped(job) && !paused.Contains(job.WorkspaceId ?? "")
                && _takingBack.TryAdd(jobId, true))
                _ = TakeBackAsync(job, ct);
        }
        gate.Changed();
        return next;
    }

    private async Task LookAgainAsync(string jobId)
    {
        await host.WhenEnded(jobId).ConfigureAwait(false);
        _stopping.TryRemove(jobId, out _);
        _changed.Release();
    }

    private bool Stopped(JobState job) => !host.IsRunning(job.Id)
        && (job.Paused || (_interrupted.ContainsKey(job.Id) && job is { Status: JobStatus.Failed, Reason: CapatazInitializer.InterruptedReason
            or JobRunner.ShutdownReason or JobService.PreparingInterruptedReason }));

    private async Task TakeBackAsync(JobState job, CancellationToken ct)
    {
        try
        {
            using var turn = await gate.WaitAsync(job.Id, job.WorkspaceId, job.CreatedAt, held: true, null, ct).ConfigureAwait(false);
            // A person may have resumed or discarded it while it waited for its turn.
            if (await jobs.GetAsync(job.Id, ct).ConfigureAwait(false) is not { Discarded: false } now || !Stopped(now))
                return;
            var resumed = await jobs.ResumeAsync(job.Id, ct).ConfigureAwait(false);
            logger.LogInformation("Job {JobId} goes on with its project: {Status} {Detail}", job.Id, resumed.Status, resumed.Detail);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not take back job {JobId} with its project", job.Id);
        }
        finally
        {
            _interrupted.TryRemove(job.Id, out _);
            _takingBack.TryRemove(job.Id, out _);
        }
    }
}
