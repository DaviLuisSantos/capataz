using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Jobs;

/// <summary>
/// Warns on a job that its checkout is behind the remote: a <c>job.remote_behind</c> event written whenever the check
/// answers. The job does not wait for it.
/// </summary>
public sealed class RemoteBehindNotifier(IRemoteChecker remote, IEventStore store, ILogger<RemoteBehindNotifier> logger)
{
    private readonly JobEventLog eventLog = new(store);

    /// <summary>The returned task never fails; only tests wait for it.</summary>
    public async Task StartAsync(string jobId, JobCreated job)
    {
        try
        {
            if (await remote.CheckAsync(job.RepoPath, CancellationToken.None).ConfigureAwait(false) is not { } behind)
                return;
            // Terminal events are written in many places, so none of them waits for the check: a job already finished is
            // left alone here. One that slips in between only fills Behind, never the status.
            var events = await store.ReadJobAsync(jobId, 0, CancellationToken.None).ConfigureAwait(false);
            if (JobProjection.Fold(events, DateTimeOffset.UtcNow).IsTerminal)
                return;
            await eventLog.AppendAsync(jobId, JobEventTypes.JobRemoteBehind, behind).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Job {JobId}: the remote check was not recorded", jobId);
        }
    }
}
