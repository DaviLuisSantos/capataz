using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>Who takes part in a race, and the plan that gives each of them the whole request.</summary>
public static class RaceRoster
{
    /// <summary>
    /// One worker per model family (the one with the lowest CostRank, then the name), and the <paramref name="n"/> families
    /// whose pick is cheapest. Null when there are fewer than <paramref name="n"/> families.
    /// </summary>
    public static IReadOnlyList<WorkerEntry>? Pick(IReadOnlyList<WorkerEntry> eligible, int n)
    {
        var picks = eligible
            .GroupBy(e => ModelFamilies.Of(e, null), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(e => e.CostRank).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).First())
            .ToList();
        if (picks.Count < n)
            return null;

        return picks
            .OrderBy(e => e.CostRank)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Take(n)
            .ToList();
    }

    /// <summary>One independent subtask per worker, each carrying the whole request; the title is the one of a plan-less job.</summary>
    public static Plan Plan(string prompt, IReadOnlyList<string> workers)
    {
        var line = string.Join(' ', prompt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var title = line.Length <= 80 ? line : line[..77].TrimEnd() + "...";
        return new Plan(workers
            .Select((worker, i) => new Subtask(SubtaskId(i + 1), title, prompt, [], [],
                "The request is done and the build and tests pass.", worker))
            .ToList());
    }

    /// <summary>The id of the i-th contestant (1-based): <c>race-1</c>, <c>race-2</c>...</summary>
    public static string SubtaskId(int i) => $"race-{i}";
}
