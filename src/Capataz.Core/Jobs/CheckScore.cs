using System.Text.RegularExpressions;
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
    /// Whether none of the errors of <paramref name="best"/> is reported any more and <paramref name="now"/> has only others, at the same
    /// stage. Typst stops at the first part with errors, so the first ones may be solved, and those of a later part appear, or be hidden
    /// behind a new one of an earlier part: the count says nothing of such a commit, and <see cref="NextLayer"/> tells the two apart. In a
    /// stage that reports everything at once the count does say, and this is never true.
    /// </summary>
    internal static bool OnlyOtherErrors(CheckRun best, CheckRun now)
    {
        if (best.Passed || now.Passed || best.Stages.Count != now.Stages.Count || best.Stages[^1].Stage != now.Stages[^1].Stage)
            return false;
        var (before, after) = (Errors(best), Errors(now));
        return before.Count > 0 && after.Count > 0 && !after.Overlaps(before);
    }

    /// <summary>
    /// Whether the errors of <paramref name="best"/> are solved: there are only others (<see cref="OnlyOtherErrors"/>), and every one of
    /// them was already there, hidden (<see cref="AttemptFiles.Hid"/>).
    /// </summary>
    /// <param name="past">The errors of every commit the repairs went through (<see cref="Errors"/>): one that comes back is no progress.</param>
    /// <param name="files">What changed from one commit to the other; null when it is not known, and then no error counts as hidden.</param>
    internal static bool NextLayer(CheckRun best, CheckRun now, IReadOnlySet<string> past, AttemptFiles? files) =>
        files is not null && OnlyOtherErrors(best, now) && !now.Stages[^1].TimedOut
        && !Errors(now).Overlaps(past) && Blocking(now).All(files.Hid);

    /// <summary>
    /// Whether <paramref name="now"/> is better (positive), as good (zero) or worse than <paramref name="best"/>: by score, except that
    /// with <see cref="OnlyOtherErrors"/> it is better when they are those of <see cref="NextLayer"/> and worse when not, and that an
    /// error solved in an earlier commit that is back is a step back.
    /// </summary>
    public static int Compare(CheckRun best, CheckRun now, IReadOnlySet<string> past, AttemptFiles? files) =>
        OnlyOtherErrors(best, now) ? NextLayer(best, now, past, files) ? 1 : -1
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
            : OnlyOtherErrors(best, discarded)
            ? $"left {Errors(discarded).Count} new error(s) in the {stage} stage that may hide the earlier ones ({string.Join("; ", Errors(discarded).Take(3))})"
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

/// <summary>What an attempt did to the files, from the commit it started from to the one it left.</summary>
/// <param name="Changed">Every path that differs, both paths of a renamed file and that of a deleted one included.</param>
/// <param name="Present">The paths of the commit it left.</param>
/// <param name="Uncovered">Errors already known to have been in the first commit (<see cref="RepairOutcome.UncoveredErrors"/>).</param>
public sealed record AttemptFiles(IReadOnlyCollection<string> Changed, IReadOnlyCollection<string> Present, IReadOnlyCollection<string>? Uncovered = null)
{
    /// <summary>
    /// Whether the error was in the first commit too, hidden by others: it is in a file of the commit that the attempt left alone, and
    /// names none it changed (the part that calls the theme where it fails, a file that is no longer there).
    /// </summary>
    internal bool Hid(CheckFinding error)
    {
        if (Uncovered?.Contains(TypstDiagnostics.Identity(error)) == true)
            return true;
        if (error.File is not { } file || !Present.Contains(file) || Changed.Contains(file))
            return false;
        var text = (error.Message.StartsWith(file, StringComparison.Ordinal) ? error.Message[file.Length..] : error.Message).Replace('\\', '/');
        return !Changed.Any(path => Regex.IsMatch(text, $@"(?<![\w.-]){Regex.Escape(path)}(?![\w-])", RegexOptions.IgnoreCase));
    }
}
