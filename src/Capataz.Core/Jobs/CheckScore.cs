using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <summary>
/// How far a commit got in the stages: more stages cleared, then fewer blocking findings, then fewer warnings. The greater, the better.
/// </summary>
/// <param name="PassedStages">Stages that did not stop the run (one that is not blocking never does).</param>
/// <param name="BlockingCount">Blocking findings of the stage that stopped the run.</param>
/// <param name="WarningCount">Warnings of every stage.</param>
public readonly record struct CheckScore(int PassedStages, int BlockingCount, int WarningCount) : IComparable<CheckScore>
{
    public static CheckScore Of(CheckRun run) => new(
        run.Stages.Count - (run.Passed ? 0 : 1),
        Blocking(run).Count(),
        run.Stages.Sum(s => s.Findings.Count(f => f.Severity == "warning")));

    public int CompareTo(CheckScore other)
    {
        var stages = PassedStages.CompareTo(other.PassedStages);
        if (stages != 0)
            return stages;
        var blocking = other.BlockingCount.CompareTo(BlockingCount);
        return blocking != 0 ? blocking : other.WarningCount.CompareTo(WarningCount);
    }

    /// <summary>Tells the next repair what the discarded one made worse than <paramref name="best"/>.</summary>
    internal static string Regression(CheckRun best, CheckRun discarded)
    {
        var known = Blocking(best).CountBy(f => f.Rule).ToDictionary(StringComparer.Ordinal);
        var introduced = Blocking(discarded).CountBy(f => f.Rule)
            .Select(r => (Rule: r.Key, Count: r.Value - known.GetValueOrDefault(r.Key)))
            .Where(r => r.Count > 0)
            .ToList();
        var stage = discarded.Passed ? null : discarded.Stages[^1].Stage;

        var what = introduced.Count > 0
            ? $"introduced {introduced.Sum(r => r.Count)} new blocking finding(s) ({string.Join(", ", introduced.Select(r => r.Rule))}) in the {stage} stage"
            : stage is not null && Of(discarded).PassedStages < Of(best).PassedStages
                ? $"the {stage} stage no longer passed"
                : "left more warnings than before";
        return $"Previous repair attempt regressed: {what} and was discarded. Its changes are not in this working copy.";
    }

    private static IEnumerable<CheckFinding> Blocking(CheckRun run) =>
        run.Passed ? [] : run.Stages[^1].Findings.Where(f => f.Severity == "blocking");
}
