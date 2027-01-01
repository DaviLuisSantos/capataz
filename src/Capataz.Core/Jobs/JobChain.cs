using System.Collections.Concurrent;
using Capataz.Core.Events;
using Capataz.Core.Orchestration;
using Capataz.Core.Streaming;

namespace Capataz.Core.Jobs;

/// <summary>What a job must reach for the ones that wait for it to start.</summary>
public static class WaitConditions
{
    public const string Completed = "completed", Verified = "verified", Merged = "merged";

    public static readonly IReadOnlyList<string> All = [Completed, Verified, Merged];

    /// <summary>The condition a request means (none: completed); null for an unknown one.</summary>
    public static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? Completed
            : All.FirstOrDefault(c => string.Equals(c, value.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>A job starts once every one of <paramref name="Jobs"/> reached <paramref name="Until"/> (see <see cref="WaitConditions"/>).</summary>
public sealed record JobWait(IReadOnlyList<string> Jobs, string Until)
{
    /// <summary>The wait a settled request asks for; null when it asks for none.</summary>
    public static JobWait? Of(CreateJobRequest request) =>
        request.WaitFor is { Count: > 0 } jobs ? new JobWait(jobs, WaitConditions.Normalize(request.WaitUntil) ?? WaitConditions.Completed) : null;
}

/// <param name="Met">True: reached. False: it no longer can. Null: not yet.</param>
/// <param name="Reason">Why it no longer can.</param>
public sealed record WaitVerdict(bool? Met, string? Reason = null);

/// <summary>
/// Holds a job until the ones it waits for reach its condition. It runs in the host as a preparing job, so a cancel reaches
/// it, but uses no worker and no quota, and counts as waiting for the deferred jobs and for a restart.
/// </summary>
/// <remarks>A request can only name jobs that already exist, and a wait is never edited: there is no way to write a cycle.</remarks>
public sealed class JobChain(TaskEventHub hub, JobAdmission admission)
{
    /// <summary>The <see cref="JobFailed.FailureKind"/> of a job that did not start because one it waited for did not get there.</summary>
    public const string WaitFailed = "wait_failed";

    public const string Met = "met", Released = "released";

    private static readonly HashSet<string> Decisive = new(StringComparer.Ordinal)
    {
        JobEventTypes.JobCompleted, JobEventTypes.JobFailed, JobEventTypes.JobCancelled, JobEventTypes.JobMerged,
        JobEventTypes.JobDiscarded, JobEventTypes.JobSynced,
    };

    private readonly ConcurrentDictionary<string, TaskCompletionSource> _releases = new(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="job"/> reached the condition. One that was escalated is judged by the job that replaced it.</summary>
    public static WaitVerdict Judge(string id, JobState? job, string until)
    {
        if (job is null)
            return new(false, $"job {id} no longer exists");
        if (!job.IsTerminal)
            return new(null);
        if (job.Discarded && !job.Merged)
            return new(false, $"job {id} was discarded");
        switch (job.Status)
        {
            // A plan waits for its approval, and a paused or interrupted job for its resume.
            case JobStatus.Planned:
            case JobStatus.Cancelled when job.Paused:
            case JobStatus.Failed when job.Reason is JobRunner.ShutdownReason or JobService.PreparingInterruptedReason or CapatazInitializer.InterruptedReason:
                return new(null);
            case JobStatus.Cancelled:
                return new(false, $"job {id} was cancelled");
            case JobStatus.Failed:
                return new(false, $"job {id} failed" + (string.IsNullOrWhiteSpace(job.Reason) ? "" : $": {job.Reason}"));
        }
        return until switch
        {
            WaitConditions.Verified when job.Unverified => new(false, $"job {id} completed without verification"),
            WaitConditions.Verified when job.Missing.Count > 0 => new(false, $"job {id} delivered only part of its plan"),
            // Without a branch there is nothing to merge.
            WaitConditions.Merged when !job.Merged && job.IntegrationBranch is not null => new(null),
            _ => new(true),
        };
    }

    /// <summary>The job that stands for <paramref name="id"/> now: itself, or the one it was escalated to.</summary>
    public static async Task<string> FollowAsync(
        string id, Func<string, CancellationToken, Task<JobState?>> read, CancellationToken ct)
    {
        while ((await read(id, ct).ConfigureAwait(false))?.EscalatedTo is { } next)
            id = next;
        return id;
    }

    /// <summary>
    /// Returns why the wait of <paramref name="jobId"/> ended (<see cref="Met"/> or <see cref="Released"/>), or the failure:
    /// the first of the jobs that can no longer reach the condition ends it.
    /// </summary>
    public async Task<(string Reason, string? Failure)> WaitAsync(
        string jobId, JobWait wait, Func<string, CancellationToken, Task<JobState?>> read, CancellationToken ct)
    {
        using var held = admission.Hold(jobId);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var release = _releases.GetOrAdd(jobId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        try
        {
            var pending = wait.Jobs.Select(id => WaitOneAsync(id, wait.Until, read, stop.Token)).ToList();
            while (pending.Count > 0)
            {
                var ended = await Task.WhenAny([release.Task, .. pending]).ConfigureAwait(false);
                if (ended == release.Task)
                    return (Released, null);
                var one = (Task<string?>)ended;
                pending.Remove(one);
                if (await one.ConfigureAwait(false) is { } failure)
                    return (Met, failure);
            }
            return (Met, null);
        }
        finally
        {
            _releases.TryRemove(jobId, out _);
            await stop.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Lets a waiting job start now. False when it is not waiting here.</summary>
    public bool Release(string jobId) => _releases.TryGetValue(jobId, out var release) && release.TrySetResult();

    /// <summary>Null once the job reached the condition; otherwise why it no longer can.</summary>
    private async Task<string?> WaitOneAsync(
        string id, string until, Func<string, CancellationToken, Task<JobState?>> read, CancellationToken ct)
    {
        while (true)
        {
            // Before the job is read, so what happens in between is not missed.
            using var events = hub.SubscribeJob(id);
            while (true)
            {
                var job = await read(id, ct).ConfigureAwait(false);
                if (job is { IsTerminal: true, EscalatedTo: { } next })
                {
                    id = next;
                    break;
                }
                var verdict = Judge(id, job, until);
                if (verdict.Met is { } met)
                    return met ? null : verdict.Reason;
                while (!Decisive.Contains((await events.Reader.ReadAsync(ct).ConfigureAwait(false)).Type))
                {
                }
            }
        }
    }
}
