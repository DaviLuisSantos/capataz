using System.Security.Cryptography;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Artifacts;

/// <summary>
/// The files jobs deliver: one blob per content under the data directory, and an event in the job's log for each file
/// kept or removed.
/// </summary>
public sealed class ArtifactStore(DataPaths paths, IEventStore store, IOptions<CapatazOptions> options)
{
    private const int HeadBytes = 4096;

    // Version numbers, size limits and "is this blob still used" are read and then acted on, one at a time.
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Keeps a copy of the file; null, with nothing written, when it is over a size limit.</summary>
    public async Task<ArtifactStored?> StoreAsync(string jobId, string sourcePath, string name, string role,
        string? subtaskId, string? stage, IReadOnlyDictionary<string, string>? meta, CancellationToken ct)
    {
        var limits = options.Value.Artifacts;
        var maxFile = limits.MaxFileMb * 1024L * 1024L;
        if (new FileInfo(sourcePath).Length > maxFile)
            return null;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
            var stored = events
                .Where(e => e.Type == JobEventTypes.ArtifactStored)
                .Select(e => e.GetPayload<ArtifactStored>())
                .ToList();
            var pruned = events
                .Where(e => e.Type == JobEventTypes.ArtifactPruned)
                .Select(e => e.GetPayload<ArtifactPruned>().Id)
                .ToHashSet(StringComparer.Ordinal);

            Directory.CreateDirectory(paths.ArtifactsDirectory);
            var temp = Path.Combine(paths.ArtifactsDirectory, $"{Guid.NewGuid():N}.tmp");
            try
            {
                // The hash and the type come from the copy, so they match the blob even if the source changes.
                File.Copy(sourcePath, temp);
                string sha256, mime;
                long size;
                await using (var content = File.OpenRead(temp))
                {
                    size = content.Length;
                    var head = new byte[HeadBytes];
                    var read = await content.ReadAtLeastAsync(head, HeadBytes, throwOnEndOfStream: false, ct).ConfigureAwait(false);
                    mime = MimeSniffer.Detect(head.AsSpan(0, read), name);
                    content.Position = 0;
                    sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(content, ct).ConfigureAwait(false));
                }

                var jobSize = stored.Where(a => !pruned.Contains(a.Id)).Sum(a => a.Size);
                if (size > maxFile || jobSize + size > limits.MaxJobMb * 1024L * 1024L)
                    return null;

                var blob = BlobPath(sha256);
                if (!File.Exists(blob))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(blob)!);
                    File.Move(temp, blob, overwrite: true);
                }

                // Pruned versions count too: a number is never used twice for a name.
                var version = stored.Where(a => a.Name == name).Select(a => a.Version).DefaultIfEmpty().Max() + 1;
                var artifact = new ArtifactStored(Guid.NewGuid().ToString("N"), name, role, mime, size, sha256,
                    version, subtaskId, stage, meta);
                await store.AppendAsync(jobId, JobEventTypes.ArtifactStored, artifact,
                    new EventScope(jobId, subtaskId), CancellationToken.None).ConfigureAwait(false);
                return artifact;
            }
            finally
            {
                // No-op after a successful move.
                File.Delete(temp);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Where the content with this hash is, or null when there is no such blob.</summary>
    public string? PathOf(string sha256)
    {
        // Only a full hex hash is turned into a path.
        if (sha256.Length != 64 || !sha256.All(char.IsAsciiHexDigit))
            return null;

        var blob = BlobPath(sha256.ToLowerInvariant());
        return File.Exists(blob) ? blob : null;
    }

    /// <summary>Removes the artifact from its job; the blob goes too when no other live artifact has its content.</summary>
    public async Task PruneAsync(string jobId, ArtifactStored artifact, string reason, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await store.AppendAsync(jobId, JobEventTypes.ArtifactPruned, new ArtifactPruned(artifact.Id, reason),
                new EventScope(jobId, artifact.SubtaskId), CancellationToken.None).ConfigureAwait(false);

            var events = await store.ReadByTypesAsync(
                [JobEventTypes.ArtifactStored, JobEventTypes.ArtifactPruned],
                DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
            var pruned = events
                .Where(e => e.Type == JobEventTypes.ArtifactPruned)
                .Select(e => e.GetPayload<ArtifactPruned>().Id)
                .ToHashSet(StringComparer.Ordinal);
            var used = events
                .Where(e => e.Type == JobEventTypes.ArtifactStored)
                .Select(e => e.GetPayload<ArtifactStored>())
                .Any(a => a.Sha256 == artifact.Sha256 && !pruned.Contains(a.Id));

            if (!used && PathOf(artifact.Sha256) is { } blob)
                File.Delete(blob);
        }
        finally
        {
            _gate.Release();
        }
    }

    private string BlobPath(string sha256) => Path.Combine(paths.ArtifactsDirectory, "blobs", sha256[..2], sha256);
}
