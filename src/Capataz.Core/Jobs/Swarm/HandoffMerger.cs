using System.Text.RegularExpressions;

namespace Capataz.Core.Jobs;

/// <summary>Puts the handoffs of several explorers together without a model, and checks what can be checked.</summary>
public static partial class HandoffMerger
{
    // "src/A.cs:42" and "src/A.cs#L42" name the file.
    [GeneratedRegex(@"(?::\d+(?:-\d+)?|#L\d+(?:-L?\d+)?)$")]
    private static partial Regex LineSuffix();

    /// <summary>
    /// What more explorers named comes first; a repeated item stays once and a file <paramref name="fileExists"/> does not
    /// know goes away. Null when nothing is left.
    /// </summary>
    public static ExplorerHandoff? Merge(IReadOnlyList<ExplorerHandoff> handoffs, Func<string, bool> fileExists)
    {
        var merged = new ExplorerHandoff(
            [.. MostNamed(handoffs.Select(h => h.Files.Select(CleanPath))).Where(fileExists)],
            MostNamed(handoffs.Select(h => h.EntryPoints)),
            MostNamed(handoffs.Select(h => h.TestCommands)),
            MostNamed(handoffs.Select(h => h.Risks)),
            string.Join("\n", handoffs.Select(h => h.Notes.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)));
        return merged.Files.Count + merged.EntryPoints.Count + merged.TestCommands.Count + merged.Risks.Count == 0 && merged.Notes.Length == 0
            ? null
            : merged;
    }

    private static string CleanPath(string path)
    {
        var clean = LineSuffix().Replace(path.Trim().Replace('\\', '/'), "");
        return clean.StartsWith("./", StringComparison.Ordinal) ? clean[2..] : clean;
    }

    /// <summary>With the same number of mentions, the item an explorer put higher in its own list comes first.</summary>
    private static List<string> MostNamed(IEnumerable<IEnumerable<string>> lists) =>
        [.. lists
            .SelectMany(list => list.Select(i => i.Trim()).Where(i => i.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select((item, rank) => (Item: item, Rank: rank)))
            .GroupBy(x => x.Item, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Min(x => x.Rank))
            .Select(g => g.First().Item)];
}
