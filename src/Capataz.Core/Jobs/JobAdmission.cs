using Capataz.Core.Events;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

public sealed record AdmissionDecision(bool Admit, string Reason);

/// <summary>
/// Holds a deferrable job until running it costs nothing that would be used otherwise: no other job is running and a
/// subscription it may use is under the pace of every one of its windows (quota that would be lost at the reset). One
/// deferred job is let in at a time. A job that waited <see cref="AdmissionOptions.MaxWaitHours"/> is let in anyway.
/// </summary>
public sealed class JobAdmission(
    IRouteSignals signals,
    IOptions<CapatazOptions> options,
    TimeProvider time,
    IWorkerHealth health,
    IWorkerCatalog catalog)
{
    public const string WorkerUnavailable = "worker_unavailable";

    public const string Busy = "busy", NoIdleQuota = "no_idle_quota", IdleQuota = "idle_quota", MaxWait = "max_wait",
        NoQuota = "no_quota", NearLimit = "quota_near_limit";

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly HashSet<string> _waiting = new(StringComparer.Ordinal);

    public int Waiting
    {
        get { lock (_gate) return _waiting.Count; }
    }

    /// <summary>
    /// The jobs of <paramref name="jobs"/> that are doing something. A deferred one still waiting has nothing to lose with a
    /// restart (it waits again), and may wait for days: it must not hold one back.
    /// </summary>
    public int Active(JobRunnerHost jobs) => Math.Max(0, jobs.Running - Waiting);

    /// <summary>
    /// Counts the job among the waiting ones until disposed: one that waits for other jobs must not keep a deferred job, maybe
    /// the very one it waits for, from being let in.
    /// </summary>
    public IDisposable Hold(string jobId)
    {
        lock (_gate)
            _waiting.Add(jobId);
        return new Held(this, jobId);
    }

    private sealed class Held(JobAdmission owner, string jobId) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
                owner._waiting.Remove(jobId);
        }
    }

    /// <param name="allowed">The workers the request names; empty when any may be used.</param>
    /// <param name="busy">Another job is preparing or running.</param>
    public static AdmissionDecision Decide(
        IReadOnlyList<QuotaSignal> quotas, IReadOnlyList<string> allowed, bool busy, TimeSpan waited, AdmissionOptions options,
        double warnAtPercent = 100, bool noSubscription = false)
    {
        // Never beside another job: an interactive one is not slowed down, and deferred ones go one at a time.
        if (busy)
            return new(false, Busy);
        var idle = quotas.FirstOrDefault(q => q.UnderPace
            && (allowed.Count == 0 || allowed.Contains(q.Worker, StringComparer.OrdinalIgnoreCase)));
        if (idle is not null)
            return new(true, $"{IdleQuota}: {idle.Worker}");
        // Named workers that have no subscription (pay-per-use): there is no quota to wait for. A subscription whose
        // reading is missing is not that: the job waits for the reading.
        if (noSubscription)
            return new(true, NoQuota);
        if (!(options.MaxWaitHours > 0 && waited >= TimeSpan.FromHours(options.MaxWaitHours)))
            return new(false, NoIdleQuota);
        // The longest wait never spends a subscription that is already near its limit for its pace: with every named
        // worker there, the job goes on waiting for the window to advance or renew.
        var named = quotas.Where(q => allowed.Contains(q.Worker, StringComparer.OrdinalIgnoreCase)).ToList();
        return allowed.Count > 0 && named.Count > 0 && named.All(q => q.PacedPercent >= warnAtPercent)
            ? new(false, NearLimit)
            : new(true, MaxWait);
    }

    /// <summary>
    /// Returns the reason the job was let in. <paramref name="running"/> counts the jobs in the host, the waiting ones
    /// included; <paramref name="onWaiting"/> is called once, with the reason of the first refusal.
    /// </summary>
    public async Task<string> WaitAsync(
        string jobId, string repoPath, IReadOnlyList<string> allowed, DateTimeOffset since, Func<int> running,
        Func<string, Task> onWaiting, CancellationToken ct)
    {
        var settings = options.Value.Admission;
        lock (_gate)
            _waiting.Add(jobId);
        try
        {
            var told = false;
            while (true)
            {
                IReadOnlyList<QuotaSignal> quotas;
                try
                {
                    quotas = (await signals.GetAsync(repoPath, ct).ConfigureAwait(false)).Quotas;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    quotas = [];
                }

                AdmissionDecision decision;
                lock (_gate)
                {
                    // Named workers that are all out (no credit, open circuit): running now could only fail, so the
                    // job goes on waiting for one of them, whatever the time it already waited.
                    decision = allowed.Count > 0 && health is not null && !allowed.Any(w => health.IsAvailable(w))
                        ? new AdmissionDecision(false, WorkerUnavailable)
                        : Decide(quotas, allowed, running() - _waiting.Count > 0, _time.GetUtcNow() - since, settings,
                            options.Value.Router.EffectiveWarnAtPercent,
                            allowed.Count > 0 && catalog is not null && allowed.All(w => catalog.Get(w).QuotaSource is null));
                    // Leaves the waiting set inside the lock: the next one to look already sees this job as running.
                    if (decision.Admit)
                        _waiting.Remove(jobId);
                }
                if (decision.Admit)
                    return decision.Reason;
                if (!told)
                {
                    told = true;
                    await onWaiting(decision.Reason).ConfigureAwait(false);
                }
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, settings.PollSeconds)), _time, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_gate)
                _waiting.Remove(jobId);
        }
    }
}
