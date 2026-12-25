using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Api;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;

namespace Capataz.Server;

/// <summary>
/// Runs the postMerge and onFailure hooks of a repository when its job says so, whoever merged it (web, CLI, MCP or the
/// automatic merge). It only records <c>hook.finished</c>: a failed hook never changes the result of the job.
/// The live stream only wakes it up: what to run comes from the log, after the last event handled, which is kept in a file.
/// So what a server that stopped left behind runs at the next start, and a hook it was in the middle of runs again.
/// </summary>
public sealed class HookEventService(
    TaskEventHub hub,
    IEventStore store,
    HookRunner hooks,
    DataPaths paths,
    TimeProvider time,
    ILogger<HookEventService> logger) : BackgroundService
{
    /// <summary>The last event handled, and when it happened.</summary>
    private sealed record Cursor(long Id, DateTimeOffset At);

    private static readonly string[] Types = [JobEventTypes.JobMerged, JobEventTypes.JobAutoMerge, JobEventTypes.JobFailed];

    // Older than this, a deploy that did not run is no longer what the user expects to happen.
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    // The clock of the machine may go back a little between two events.
    private static readonly TimeSpan Overlap = TimeSpan.FromMinutes(5);

    private string CursorFile => Path.Combine(paths.Root, "hooks-cursor.json");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!hooks.Enabled)
        {
            // What happens while the hooks are off does not run when they are turned on.
            File.Delete(CursorFile);
            return;
        }

        using var sub = hub.SubscribeAll();
        await TryDrainAsync(stoppingToken).ConfigureAwait(false);
        await foreach (var e in sub.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            if (e.Durable && Types.Contains(e.Type))
                await TryDrainAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task TryDrainAsync(CancellationToken ct)
    {
        try
        {
            await DrainAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The events of the hooks could not be read");
        }
    }

    /// <summary>Runs the hooks of the events after the last one handled; the first time, it only marks where the log is.</summary>
    public async Task DrainAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var cursor = ReadCursor();
        var from = (cursor?.At ?? now) - Overlap;
        var events = await store.ReadByTypesAsync(Types, from < now - MaxAge ? now - MaxAge : from, DateTimeOffset.MaxValue, ct)
            .ConfigureAwait(false);
        if (cursor is null)
        {
            WriteCursor(new Cursor(events.Count > 0 ? events[^1].Id : 0, now));
            return;
        }

        foreach (var e in events.Where(e => e.Id > cursor.Id))
        {
            try
            {
                await DispatchAsync(e, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Job {JobId}: the hooks for {Type} did not run", e.JobId ?? e.TaskId, e.Type);
            }
            WriteCursor(new Cursor(e.Id, e.OccurredAt));
        }
    }

    public async Task DispatchAsync(TaskEvent e, CancellationToken ct)
    {
        if (!hooks.Enabled)
            return;

        var (hook, commit) = e.Type switch
        {
            JobEventTypes.JobMerged => (HookRunner.PostMerge, e.GetPayload<JobMerged>().Commit),
            JobEventTypes.JobAutoMerge when e.GetPayload<JobAutoMerged>() is { Status: MergeStatuses.Merged } merged
                => (HookRunner.PostMerge, merged.Commit),
            JobEventTypes.JobFailed when !Interrupted(e.GetPayload<JobFailed>().Reason) => (HookRunner.OnFailure, null),
            _ => ((string?)null, (string?)null),
        };
        if (hook is null)
            return;

        var jobId = e.JobId ?? e.TaskId;
        var job = JobProjection.Fold(await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false), time.GetUtcNow());
        var repo = job.RepoPath;
        if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(repo))
            return;

        var declared = HookRunner.Load(repo);
        var list = hook == HookRunner.PostMerge ? declared?.PostMerge : declared?.OnFailure;
        var variables = new Dictionary<string, string?> { ["CAPATAZ_JOB_ID"] = jobId, ["CAPATAZ_REPO"] = repo };
        if (job.IntegrationBranch is { } branch)
            variables["CAPATAZ_BRANCH"] = branch;
        if (commit is not null)
            variables["CAPATAZ_COMMIT"] = commit;
        foreach (var finished in await hooks.RunAsync(hook, list, repo, ct, variables).ConfigureAwait(false))
            await store.AppendAsync(jobId, JobEventTypes.HookFinished, finished, new EventScope(jobId, null), ct).ConfigureAwait(false);
    }

    // The server stopped, not the job: it can be resumed.
    private static bool Interrupted(string? reason) =>
        reason is JobRunner.ShutdownReason or JobService.PreparingInterruptedReason or CapatazInitializer.InterruptedReason;

    private Cursor? ReadCursor()
    {
        try
        {
            return File.Exists(CursorFile) ? JsonSerializer.Deserialize<Cursor>(File.ReadAllText(CursorFile), CapatazJson.Options) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "{File} could not be read; the hooks go on from now", CursorFile);
            return null;
        }
    }

    private void WriteCursor(Cursor cursor)
    {
        var temporary = CursorFile + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(cursor, CapatazJson.Options));
        File.Move(temporary, CursorFile, overwrite: true);
    }
}
