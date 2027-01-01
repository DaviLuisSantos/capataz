using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Options;
using System.Text.Json;

namespace Capataz.Server;

/// <summary>
/// Background service that generates titles for new root jobs (threads) when they don't have one.
/// Observes JobCreated events for root jobs (ContinuesFrom == null) and applies auto-generated titles.
/// </summary>
public sealed class ThreadTitleService(
    TaskEventHub hub,
    IThreadMetadataStore threads,
    IEventStore store,
    ThreadTitleGenerator titleGenerator,
    IOptions<CapatazOptions> options,
    ILogger<ThreadTitleService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var sub = hub.SubscribeAll();
        try
        {
            await foreach (var e in sub.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
                await HandleAsync(e, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Handles JobCreated events for root jobs; generates title if none exists.</summary>
    public async Task HandleAsync(StreamEvent e, CancellationToken ct)
    {
        if (!e.Durable || e.JobId is null)
            return;
        if (e.Type != JobEventTypes.JobCreated)
            return;

        // Check if auto-title is enabled
        if (!options.Value.Workspaces.AutoTitleEnabled)
            return;

        try
        {
            // Deserialize JobCreated from event data
            var created = e.Data.Deserialize<JobCreated>(CapatazJson.Options);
            if (created is null)
                return;

            // Only process root jobs (not continuations, nor another version of a root, which shows under its title)
            if (!string.IsNullOrWhiteSpace(created.ContinuesFrom) || !string.IsNullOrWhiteSpace(created.VersionOf))
                return;

            // Check if thread already has a title
            var thread = await threads.GetAsync(e.JobId, ct).ConfigureAwait(false);
            if (thread is not null && !string.IsNullOrWhiteSpace(thread.Title))
                return;

            // Generate title from prompt
            using var privacy = Capataz.Core.Privacy.DataScope.Enter(options.Value, created.RepoPath, sent => store.AppendAsync(
                e.JobId, JobEventTypes.DataSent, sent, new EventScope(e.JobId, null), CancellationToken.None));
            var title = await titleGenerator.GenerateAsync(created.Prompt, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(title))
                return;

            // Apply title to thread metadata
            await threads.PatchAsync(e.JobId, new ThreadMetadataPatch(Title: title), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "ThreadTitleService error handling event {EventId}", e.Id);
        }
    }
}