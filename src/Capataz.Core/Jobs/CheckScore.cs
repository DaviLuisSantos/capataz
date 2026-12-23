using Capataz.Core.Events;
using Capataz.Core.Kinds.Engines;

namespace Capataz.Core.Jobs;

/// <summary>
/// How far a commit got in the stages: more stages cleared, then fewer blocking findings, then fewer warnings. The greater, the better.
/// </summary>
/// <param name="PassedStages">Stages that did not stop the run (one that is not blocking never does).</param>
/// <param name="BlockingCount">Blocking findings of the stage that stopped the run; the most there can be when it left no readable finding.</param>
/// <param name="WarningCount">Warnings of every stage.</param>
public readonly record struct CheckScore(int PassedStages, int BlockingCount, int WarningCount) : IComparable<CheckScore>
{
    public static CheckScore Of(CheckRun run) => new(
        run.Stages.Count - (run.Passed ? 0 : 1),
        Unreadable(run) ? int.MaxValue : Blocking(run).Count(),
        run.Stages.Sum(s => s.Findings.Count(f => f.Severity == "warning")));

    public int CompareTo(CheckScore other)
    {
        var stages = PassedStages.CompareTo(other.PassedStages);
        if (stages != 0)
            return stages;
        var blocking = other.BlockingCount.CompareTo(BlockingCount);
        return blocking != 0 ? blocking : other.WarningCount.CompareTo(WarningCount);
    }

    /// <summary>
    /// Whether the errors of <paramref name="best"/> are solved and <paramref name="now"/> has only others, at the same stage. Typst
    /// stops at the first part with errors, so those of a later part appear only then, and may be more. The count says nothing of
    /// such a commit; in a stage that reports everything at once it does, and this is never true.
    /// </summary>
    /// <param name="past">The errors of every commit the repairs went through (<see cref="Errors"/>): one that comes back is no progress.</param>
    internal static bool NextLayer(CheckRun best, CheckRun now, IReadOnlySet<string> past)
    {
        if (best.Passed || now.Passed || now.Stages[^1].TimedOut || best.Stages.Count != now.Stages.Count
            || best.Stages[^1].Stage != now.Stages[^1].Stage)
            return false;
        var (before, after) = (Errors(best), Errors(now));
        return before.Count > 0 && after.Count > 0 && !after.Overlaps(before) && !after.Overlaps(past);
    }

    /// <summary>
    /// Whether <paramref name="now"/> is better (positive), as good (zero) or worse than <paramref name="best"/>: by score, except that
    /// the next errors of <see cref="NextLayer"/> are progress and an error solved in an earlier commit that is back is a step back.
    /// </summary>
    public static int Compare(CheckRun best, CheckRun now, IReadOnlySet<string> past) =>
        NextLayer(best, now, past) ? 1
        : Of(best).PassedStages == Of(now).PassedStages && Returned(best, now, past).Any() ? -1
        : Of(now).CompareTo(Of(best));

    private static IEnumerable<string> Returned(CheckRun best, CheckRun now, IReadOnlySet<string> past) =>
        Errors(now).Where(past.Contains).Except(Errors(best));

    /// <summary>What identifies the errors of a stage that stops at the first ones; empty for any other stage.</summary>
    internal static HashSet<string> Errors(CheckRun run)
    {
        var blocking = Blocking(run).ToList();
        return blocking.All(f => f.Rule == TypstDiagnostics.ErrorRule)
            ? blocking.Select(TypstDiagnostics.Identity).ToHashSet(StringComparer.Ordinal)
            : [];
    }

    /// <summary>Tells the next repair what the discarded one made worse than <paramref name="best"/>.</summary>
    internal static string Regression(CheckRun best, CheckRun discarded, IReadOnlySet<string> past)
    {
        var known = Blocking(best).CountBy(f => f.Rule).ToDictionary(StringComparer.Ordinal);
        var introduced = (Unreadable(discarded) ? [] : Blocking(discarded)).CountBy(f => f.Rule)
            .Select(r => (Rule: r.Key, Count: r.Value - known.GetValueOrDefault(r.Key)))
            .Where(r => r.Count > 0)
            .ToList();
        var stage = discarded.Passed ? null : discarded.Stages[^1].Stage;

        var returned = Returned(best, discarded, past).Count();

        var what = returned > 0
            ? $"brought back {returned} error(s) that had been solved, in the {stage} stage,"
            : introduced.Count > 0
            ? $"introduced {introduced.Sum(r => r.Count)} new blocking finding(s) ({string.Join(", ", introduced.Select(r => r.Rule))}) in the {stage} stage"
            : Unreadable(discarded) && !Unreadable(best)
                ? $"the {stage} stage failed without a readable report"
            : stage is not null && Of(discarded).PassedStages < Of(best).PassedStages
                ? $"the {stage} stage no longer passed"
                : "left more warnings than before";
        return $"Previous repair attempt regressed: {what} and was discarded. Its changes are not in this working copy.";
    }

    /// <summary>A stage that broke or ran out of time says nothing of the commit: having no finding is not having no problem.</summary>
    private static bool Unreadable(CheckRun run) =>
        !run.Passed && !run.Stages[^1].Findings.Any(f => f.Severity is "blocking" or "warning" && f.Rule != CheckFindings.UnreadableRule);

    private static IEnumerable<CheckFinding> Blocking(CheckRun run) =>
        run.Passed ? [] : run.Stages[^1].Findings.Where(f => f.Severity == "blocking");
}
