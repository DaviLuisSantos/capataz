using Capataz.Core.Contracts;

namespace Capataz.Core.Jobs;

/// <param name="Unowned">Files outside the list of the subtask that no other running subtask has.</param>
/// <param name="Overlaps">By running subtask, the files of its list that were changed.</param>
public sealed record ScopeReport(IReadOnlyList<string> Unowned, IReadOnlyDictionary<string, IReadOnlyList<string>> Overlaps);

/// <summary>Compares what a subtask changed with what the plan gave it and the ones still running.</summary>
public static class ScopeWatch
{
    /// <summary>
    /// The changed files outside the list of the subtask, by who else has them. A subtask whose list is empty has no scope to
    /// leave: only the files of the others count.
    /// </summary>
    public static ScopeReport Classify(Plan plan, string subtaskId, IReadOnlyList<string> changed, Func<string, bool> isRunning)
    {
        var own = plan.Subtasks.First(s => s.Id == subtaskId).Files ?? [];
        var outside = changed.Where(f => !Has(own, f)).ToList();
        var overlaps = plan.Subtasks
            .Where(s => s.Id != subtaskId && isRunning(s.Id))
            .Select(s => (s.Id, Files: (IReadOnlyList<string>)[.. outside.Where(f => Has(s.Files, f))]))
            .Where(x => x.Files.Count > 0)
            .ToDictionary(x => x.Id, x => x.Files);
        return new ScopeReport(
            own.Count == 0 ? [] : [.. outside.Where(f => !overlaps.Values.Any(files => files.Contains(f)))], overlaps);
    }

    /// <summary>By running subtask, the changed files it edits or reads: what it has of them is out of date.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Stale(
        Plan plan, string subtaskId, IReadOnlyList<string> changed, Func<string, bool> isRunning) =>
        plan.Subtasks
            .Where(s => s.Id != subtaskId && isRunning(s.Id))
            .Select(s => (s.Id, Files: (IReadOnlyList<string>)[.. changed.Where(f => Has(s.Files, f) || Has(s.ContextFiles, f))]))
            .Where(x => x.Files.Count > 0)
            .ToDictionary(x => x.Id, x => x.Files);

    private static bool Has(IReadOnlyList<string>? files, string file) =>
        files?.Any(f => string.Equals(Normal(f), Normal(file), StringComparison.OrdinalIgnoreCase)) == true;

    private static string Normal(string path) => path.Replace('\\', '/').Trim().TrimStart('.', '/');
}
