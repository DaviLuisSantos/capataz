using System.Collections.Concurrent;
using Capataz.Core.Events;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Jobs;

/// <summary>Runs jobs in the background and lets them be cancelled; a shutdown interrupts them.</summary>
public sealed class JobRunnerHost(JobRunner runner, ILogger<JobRunnerHost> logger)
{
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentDictionary<string, Entry> _jobs = new();

    public int Running => _jobs.Count;

    /// <summary>Starts running the job (its job.created event is already written).</summary>
    public bool IsRunning(string jobId) => _jobs.ContainsKey(jobId);

    public void Start(string jobId, JobCreated job, JobResume? resume = null)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        var entry = new Entry(cts);
        if (!_jobs.TryAdd(jobId, entry))
        {
            cts.Dispose();
            throw new InvalidOperationException($"Job {jobId} is already running.");
        }

        entry.Task = Task.Run(async () =>
        {
            try
            {
                await runner.RunAsync(jobId, job, cts.Token, _shutdown.Token, resume).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Job {JobId} runner failed", jobId);
            }
            finally
            {
                _jobs.TryRemove(jobId, out _);
                cts.Dispose();
            }
        });
    }

    /// <summary>Requests cancellation. False when the job is not running here.</summary>
    public bool Cancel(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var entry))
            return false;
        try
        {
            entry.Cts.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false; // finished meanwhile
        }
    }

    /// <summary>Interrupts every running job and waits for them to write their terminal events.</summary>
    public async Task StopAsync(CancellationToken ct)
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        var tasks = _jobs.Values.Select(e => e.Task).Where(t => t is not null).Cast<Task>().ToArray();
        try
        {
            await Task.WhenAll(tasks).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Shutdown did not wait for all jobs; they will be marked interrupted on the next start");
        }
    }

    private sealed class Entry(CancellationTokenSource cts)
    {
        public CancellationTokenSource Cts { get; } = cts;
        public Task? Task { get; set; }
    }
}
