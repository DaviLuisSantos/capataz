using Capataz.Core.Events;
using Capataz.Core.Kinds;
using Capataz.Core.Processes;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.FileSystemGlobbing.Abstractions;

namespace Capataz.Core.Artifacts;

/// <summary>
/// Stores the files of a folder that match the declared outputs. Only files whose real location is inside that folder
/// count, and symbolic links and junctions are neither followed nor collected.
/// </summary>
public sealed class ArtifactCollector(ArtifactStore store)
{
    /// <summary>A file that matches more than one output is stored once, with the role of the first.</summary>
    /// <param name="meta">Receives each file's relative name and returns what is stored with it; null = nothing.</param>
    public async Task<IReadOnlyList<ArtifactStored>> CollectAsync(string jobId, string root, IReadOnlyList<OutputSpec> outputs,
        string? subtaskId, string? stage, CancellationToken ct, Func<string, IReadOnlyDictionary<string, string>?>? meta = null)
    {
        var stored = new List<ArtifactStored>();
        foreach (var (file, name, role) in Matches(root, outputs))
        {
            ct.ThrowIfCancellationRequested();
            var artifact = await store.StoreAsync(jobId, file, name, role, subtaskId, stage, meta?.Invoke(name), ct).ConfigureAwait(false);
            if (artifact is not null)
                stored.Add(artifact);
        }
        return stored;
    }

    /// <summary>The relative names of the files <see cref="CollectAsync"/> would store, without keeping them.</summary>
    public IReadOnlyList<string> List(string root, IReadOnlyList<OutputSpec> outputs) =>
        Matches(root, outputs).Select(m => m.Name).ToList();

    private static IEnumerable<(string File, string Name, string Role)> Matches(string root, IReadOnlyList<OutputSpec> outputs)
    {
        var folder = Path.GetFullPath(root);
        if (!Directory.Exists(folder))
            yield break;

        var realFolder = RealPath.Resolve(folder);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var output in outputs)
        {
            var matcher = new Matcher();
            matcher.AddInclude(output.Glob);
            var matches = matcher.Execute(new LinkFreeDirectory(new DirectoryInfo(folder))).Files;
            foreach (var match in matches.Select(f => f.Path).Order(StringComparer.Ordinal).ToList())
            {
                var file = Path.GetFullPath(Path.Combine(folder, match));
                if (IsCollectable(realFolder, file) && seen.Add(file))
                    yield return (file, Path.GetRelativePath(folder, file).Replace('\\', '/'), output.Role);
            }
        }
    }

    private static bool IsCollectable(string realFolder, string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return false;
        var real = Path.Combine(RealPath.Resolve(info.DirectoryName!), info.Name);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return real.StartsWith(Path.TrimEndingDirectorySeparator(realFolder) + Path.DirectorySeparatorChar, comparison);
    }

    /// <summary>A folder as the matcher sees it: without links, so it never walks into one (nor loops through it).</summary>
    private sealed class LinkFreeDirectory(DirectoryInfo directory, bool isParent = false) : DirectoryInfoBase
    {
        private static readonly EnumerationOptions Options = new()
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
        };

        public override string Name => isParent ? ".." : directory.Name;

        public override string FullName => directory.FullName;

        public override DirectoryInfoBase? ParentDirectory =>
            directory.Parent is { } parent ? new LinkFreeDirectory(parent) : null;

        public override IEnumerable<FileSystemInfoBase> EnumerateFileSystemInfos() =>
            directory.EnumerateFileSystemInfos("*", Options).Select(entry => entry is DirectoryInfo child
                ? (FileSystemInfoBase)new LinkFreeDirectory(child)
                : new FileInfoWrapper((FileInfo)entry));

        // The matcher asks for ".." by name; a pattern that climbs out is then refused by IsCollectable.
        public override DirectoryInfoBase? GetDirectory(string path) =>
            new LinkFreeDirectory(new DirectoryInfo(Path.Combine(directory.FullName, path)), path == "..");

        public override FileInfoBase? GetFile(string path) =>
            new FileInfoWrapper(new FileInfo(Path.Combine(directory.FullName, path)));
    }
}
