using Capataz.Core.Git;

namespace Capataz.Core.Memory;

/// <summary>How the files a memory cites compare with the commit a job starts from.</summary>
public enum CitationState { Same, Changed, Missing }

/// <summary>Checks the evidence of a memory against a commit of its repository.</summary>
public static class MemoryCitations
{
    /// <summary>
    /// The blob of each path at <paramref name="commit"/>, keyed by the path; a path that is not a file there (or a
    /// commit or folder git cannot read) has no entry.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string>> BlobsAsync(
        GitClient git, string repo, string commit, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var blobs = new Dictionary<string, string>(StringComparer.Ordinal);
        // A path out of the repository would make git refuse the whole list.
        var wanted = paths
            .Where(p => !string.IsNullOrWhiteSpace(p) && !p.Contains('\0') && !Path.IsPathRooted(p)
                && !p.Split('/', '\\').Contains(".."))
            .ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0 || string.IsNullOrWhiteSpace(commit) || commit.StartsWith('-') || !Directory.Exists(repo))
            return blobs;

        var result = await git.RunAsync(repo, ["--literal-pathspecs", "ls-tree", "-z", commit, "--", .. wanted], ct)
            .ConfigureAwait(false);
        if (!result.Success)
            return blobs;

        // "<mode> <type> <object>\t<path>", one per NUL.
        foreach (var entry in result.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = entry.IndexOf('\t');
            if (tab < 0)
                continue;
            if (entry[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, "blob", var blob]
                && wanted.Contains(entry[(tab + 1)..]))
                blobs[entry[(tab + 1)..]] = blob;
        }

        return blobs;
    }

    /// <summary>
    /// <see cref="CitationState.Missing"/> when any cited file is gone, else <see cref="CitationState.Changed"/> when any
    /// has another blob than the cited one. A citation without a blob only asks for the file to be there.
    /// </summary>
    public static CitationState Check(IReadOnlyList<MemoryCitation> citations, IReadOnlyDictionary<string, string> blobs)
    {
        var state = CitationState.Same;
        foreach (var citation in citations)
        {
            if (!blobs.TryGetValue(citation.Path, out var blob))
                return CitationState.Missing;
            if (citation.Blob is not null && !string.Equals(citation.Blob, blob, StringComparison.Ordinal))
                state = CitationState.Changed;
        }

        return state;
    }
}
