using System.Collections.Concurrent;
using Capataz.Core.Artifacts;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Microsoft.AspNetCore.Mvc;

namespace Capataz.Server;

/// <summary>
/// The files a job delivered: the list per job and the content of one. No request parameter ever becomes a path: what
/// is served is the blob named by the hash recorded in the job's log.
/// </summary>
public static class ArtifactEndpoints
{
    /// <summary>What a browser may show in place; everything else is downloaded.</summary>
    private static readonly HashSet<string> InlineTypes = new(StringComparer.Ordinal)
    {
        "image/png", "image/jpeg", "image/webp", "video/mp4", "video/webm", "application/pdf", "audio/wav", "audio/mpeg",
    };

    /// <summary>One item of <c>GET /jobs/{id}/artifacts</c>.</summary>
    public sealed record ArtifactItem(
        string Id, string Name, string Role, string Mime, long Size, int Version, string? Stage, string? SubtaskId,
        IReadOnlyDictionary<string, string>? Meta);

    public static IEndpointRouteBuilder MapArtifactEndpoints(this IEndpointRouteBuilder app)
    {
        var index = new ArtifactIndex(app.ServiceProvider.GetRequiredService<IEventStore>());
        app.MapGet("/jobs/{id}/artifacts",
            (string id, bool? all, [FromServices] IEventStore store, CancellationToken ct) => ListAsync(id, all, store, ct));
        app.MapGet("/artifacts/{id}",
            (string id, [FromServices] ArtifactStore artifacts, HttpResponse response, CancellationToken ct) =>
                ContentAsync(id, index, artifacts, response, ct));
        return app;
    }

    /// <summary>
    /// The latest version of each name, or every version (newest first within a name) with <paramref name="all"/>;
    /// 404 for an unknown job.
    /// </summary>
    public static async Task<IResult> ListAsync(string id, bool? all, IEventStore store, CancellationToken ct)
    {
        var events = await store.ReadJobAsync(id, 0, ct);
        if (events.Count == 0)
            return Results.Problem(statusCode: 404, title: "Job not found.", detail: $"No job with id '{id}'.");

        var pruned = PrunedIds(events);
        var items = events
            .Where(e => e.Type == JobEventTypes.ArtifactStored)
            .Select(e => e.GetPayload<ArtifactStored>())
            .Where(a => !pruned.Contains(a.Id))
            .GroupBy(a => a.Name, StringComparer.Ordinal)
            .SelectMany(g => g.OrderByDescending(a => a.Version).Take(all == true ? int.MaxValue : 1))
            .Select(a => new ArtifactItem(a.Id, a.Name, a.Role, a.Mime, a.Size, a.Version, a.Stage, a.SubtaskId, a.Meta))
            .ToList();
        return Results.Ok(items);
    }

    /// <summary>The content of one artifact, with ranges; 404 when it is unknown, pruned or its blob is gone.</summary>
    public static async Task<IResult> ContentAsync(
        string id, ArtifactIndex index, ArtifactStore artifacts, HttpResponse response, CancellationToken ct)
    {
        var artifact = await index.FindAsync(id, ct);
        var blob = artifact is null ? null : artifacts.PathOf(artifact.Sha256);

        // The protective headers go on the refusal too.
        foreach (var (name, value) in ContentHeaders(artifact?.Mime, artifact?.Name))
            response.Headers[name] = value;

        if (artifact is null || blob is null)
            return Results.Problem(statusCode: 404, title: "Artifact not found.", detail: $"No artifact with id '{id}'.");

        return TypedResults.PhysicalFile(Path.GetFullPath(blob), artifact.Mime, enableRangeProcessing: true);
    }

    /// <summary>
    /// The headers of <c>GET /artifacts/{id}</c>. Without a name (nothing to serve) there is no
    /// <c>Content-Disposition</c>.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ContentHeaders(string? mime, string? name)
    {
        var headers = new Dictionary<string, string>
        {
            ["X-Content-Type-Options"] = "nosniff",
            ["Content-Security-Policy"] = "sandbox",
        };
        if (name is not null)
        {
            var disposition = mime is not null && InlineTypes.Contains(mime) ? "inline" : "attachment";
            var file = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
            headers["Content-Disposition"] = $"{disposition}; filename*=UTF-8''{Uri.EscapeDataString(file)}";
        }
        return headers;
    }

    private static HashSet<string> PrunedIds(IEnumerable<TaskEvent> events) => events
        .Where(e => e.Type == JobEventTypes.ArtifactPruned)
        .Select(e => e.GetPayload<ArtifactPruned>().Id)
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>Artifact by id, read from the <c>artifact.stored</c> events when an id is not known yet.</summary>
    public sealed class ArtifactIndex(IEventStore store)
    {
        private readonly ConcurrentDictionary<string, ArtifactStored> _byId = new(StringComparer.Ordinal);

        public async Task<ArtifactStored?> FindAsync(string id, CancellationToken ct)
        {
            if (!_byId.ContainsKey(id))
            {
                var stored = await store.ReadByTypesAsync(
                    [JobEventTypes.ArtifactStored], DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct);
                foreach (var artifact in stored.Select(e => e.GetPayload<ArtifactStored>()))
                    _byId[artifact.Id] = artifact;
            }
            if (!_byId.TryGetValue(id, out var found))
                return null;

            // Removal is read every time: the reaper prunes while the index lives.
            var pruned = await store.ReadByTypesAsync(
                [JobEventTypes.ArtifactPruned], DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct);
            return PrunedIds(pruned).Contains(id) ? null : found;
        }
    }
}
