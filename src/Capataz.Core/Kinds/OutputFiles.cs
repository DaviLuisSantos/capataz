using Microsoft.Extensions.FileSystemGlobbing;

namespace Capataz.Core.Kinds;

/// <summary>Which paths of a commit are outputs of a kind.</summary>
public static class OutputFiles
{
    /// <summary>The paths any of the globs matches, in their order; what Capataz keeps in <c>.capataz</c> is never one.</summary>
    /// <param name="paths">Relative to the repository, with forward slashes.</param>
    public static IReadOnlyList<string> Of(IEnumerable<string> paths, IReadOnlyList<OutputSpec> outputs)
    {
        if (outputs.Count == 0)
            return [];
        var matcher = new Matcher(StringComparison.OrdinalIgnoreCase);
        foreach (var output in outputs)
            matcher.AddInclude(output.Glob);
        return [.. paths.Where(p => !p.Split('/').Contains(".capataz") && matcher.Match(p).HasMatches)];
    }
}
