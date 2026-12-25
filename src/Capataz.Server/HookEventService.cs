using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Api;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;

namespace Capataz.Server;

/// <summary>
/// Runs the postMerge and onFailure hooks of a repository when its job says so, whoever merged it (web, CLI, MCP or the
/// automatic merge). It only records <c>hook.finished</c>: a failed hook never changes the result of the job.
/// </summary>
public sealed class HookEventService(
    TaskEventHub hub,
    IEventStore store,
    HookRunner hooks,
    ILogger<HookEventService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var sub = hub.SubscribeAll();
        await foreach (var e in sub.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            if (!e.Durable)
                continue;
            try
            {
                await DispatchAsync(e, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Job {JobId}: the hooks for {Type} did not run", e.JobId ?? e.TaskId, e.Type);
            }
        }
    }

    public async Task DispatchAsync(StreamEvent e, CancellationToken ct)
    {
        if (!hooks.Enabled)
            return;

        // hook.finished, which this service writes, matches none of these.
        var hook = e.Type switch
        {
            JobEventTypes.JobMerged => HookRunner.PostMerge,
            JobEventTypes.JobAutoMerge when e.Data.Deserialize<JobAutoMerged>(CapatazJson.Options)?.Status == MergeStatuses.Merged
                => HookRunner.PostMerge,
            JobEventTypes.JobFailed => HookRunner.OnFailure,
            _ => null,
        };
        if (hook is null)
            return;

        var jobId = e.JobId ?? e.TaskId;
        var events = await store.ReadAsync(jobId, 0, ct).ConfigureAwait(false);
        var repo = events.FirstOrDefault(x => x.Type == JobEventTypes.JobCreated)?.GetPayload<JobCreated>().RepoPath
            ?? events.FirstOrDefault(x => x.Type == JobEventTypes.JobAccepted)?.GetPayload<JobAccepted>().Request.RepoPath;
        if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(repo))
            return;

        var declared = HookRunner.Load(repo);
        var list = hook == HookRunner.PostMerge ? declared?.PostMerge : declared?.OnFailure;
        foreach (var finished in await hooks.RunAsync(hook, list, repo, ct).ConfigureAwait(false))
            await store.AppendAsync(jobId, JobEventTypes.HookFinished, finished, new EventScope(jobId, null), ct).ConfigureAwait(false);
    }
}
