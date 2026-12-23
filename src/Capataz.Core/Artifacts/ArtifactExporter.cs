using System.Security.Cryptography;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Persistence;

namespace Capataz.Core.Artifacts;

/// <summary>
/// Copies the final files of a job into its folder. In a git repository only ignored paths are written, and a file that
/// is there with another content is kept beside the new one.
/// </summary>
public sealed class ArtifactExporter(ArtifactStore artifacts, IEventStore store, GitClient git)
{
    /// <summary>Delivers the latest version of each final file and records it; null when the job has none, or when the merge brings them.</summary>
    public async Task<ArtifactsExported?> ExportAsync(string jobId, string targetRoot, CancellationToken ct)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (events.FirstOrDefault(e => e.Type == JobEventTypes.JobCreated)?.GetPayload<JobCreated>() is { } job
            && JobKinds.CommitsOutputs(job.Kind))
            return null;
        var pruned = events
            .Where(e => e.Type == JobEventTypes.ArtifactPruned)
            .Select(e => e.GetPayload<ArtifactPruned>().Id)
            .ToHashSet(StringComparer.Ordinal);
        var finals = events
            .Where(e => e.Type == JobEventTypes.ArtifactStored)
            .Select(e => e.GetPayload<ArtifactStored>())
            .Where(a => a.Role == ArtifactRoles.Final && !pruned.Contains(a.Id))
            .GroupBy(a => a.Name, StringComparer.Ordinal)
            .Select(g => g.MaxBy(a => a.Version)!)
            .ToList();
        if (finals.Count == 0)
            return null;

        var files = new List<string>();
        var kept = new List<string>();
        var skipped = new List<string>();
        foreach (var artifact in finals)
        {
            var name = artifact.Name;
            if (Path.IsPathRooted(name) || name.Split('/', '\\').Contains("..")
                || artifacts.PathOf(artifact.Sha256) is not { } blob
                || !await MayWriteAsync(targetRoot, name, ct).ConfigureAwait(false))
            {
                skipped.Add(name);
                continue;
            }

            try
            {
                var target = Path.GetFullPath(Path.Combine(targetRoot, name));
                var exists = File.Exists(target);
                if (exists && await HashAsync(target, ct).ConfigureAwait(false) == artifact.Sha256)
                    continue;

                var folder = Path.GetDirectoryName(target)!;
                Directory.CreateDirectory(folder);
                // Copied beside the target first: a failed copy leaves what was there untouched.
                var temp = Path.Combine(folder, $"{Guid.NewGuid():N}.tmp");
                try
                {
                    File.Copy(blob, temp);
                    if (exists)
                    {
                        var previous = $"{Path.GetFileNameWithoutExtension(target)}.anterior{Path.GetExtension(target)}";
                        File.Move(target, Path.Combine(folder, previous), overwrite: true);
                        kept.Add(Path.GetRelativePath(targetRoot, Path.Combine(folder, previous)).Replace('\\', '/'));
                    }

                    File.Move(temp, target);
                    files.Add(name);
                }
                finally
                {
                    // No-op after a successful move.
                    File.Delete(temp);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                skipped.Add(name);
            }
        }

        var exported = new ArtifactsExported(files, kept, skipped);
        // A merge asked for again finds every file in place: nothing happened, so nothing is recorded.
        if (files.Count == 0 && kept.Count == 0 && skipped.Count == 0)
            return exported;
        await store.AppendAsync(jobId, JobEventTypes.ArtifactsExported, exported,
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        return exported;
    }

    /// <summary>True for an ignored path, and for any path outside a git repository.</summary>
    private async Task<bool> MayWriteAsync(string root, string name, CancellationToken ct)
    {
        var result = await git.RunAsync(root, ["check-ignore", "-q", "--", name], ct).ConfigureAwait(false);
        return result.Success || result.StdErr.Contains("not a git repository", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var content = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(content, ct).ConfigureAwait(false));
    }
}
