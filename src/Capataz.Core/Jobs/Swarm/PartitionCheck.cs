using Capataz.Core.Contracts;

namespace Capataz.Core.Jobs;

/// <summary>Checks the split of the lead against the history of the repository.</summary>
public static class PartitionCheck
{
    /// <summary>
    /// The plan with an order between the subtasks that had none and whose files are coupled: the later one in the plan waits for
    /// the other. A file two subtasks declare was already ordered by <see cref="PlanValidator"/>.
    /// </summary>
    public static (Plan Plan, IReadOnlyList<AddedDependency> Added) Order(Plan plan, CouplingMap coupling)
    {
        var subtasks = plan.Subtasks;
        var deps = subtasks.ToDictionary(s => s.Id, s => new HashSet<string>(s.DependsOn, StringComparer.Ordinal));
        var added = new List<AddedDependency>();
        for (var i = 0; i < subtasks.Count; i++)
        {
            for (var j = i + 1; j < subtasks.Count; j++)
            {
                var (a, b) = (subtasks[i], subtasks[j]);
                if (PlanValidator.Reaches(deps, a.Id, b.Id) || PlanValidator.Reaches(deps, b.Id, a.Id))
                    continue;
                var pair = PlanValidator.Normalize(a.Files)
                    .SelectMany(fa => PlanValidator.Normalize(b.Files), (fa, fb) => (Before: fa, After: fb))
                    .FirstOrDefault(p => coupling.Coupled(p.Before, p.After));
                if (pair.Before is null)
                    continue;
                deps[b.Id].Add(a.Id);
                added.Add(new AddedDependency(b.Id, a.Id, pair.Before, pair.After));
            }
        }
        return added.Count == 0 ? (plan, added)
            : (plan with { Subtasks = [.. subtasks.Select(s => s with { DependsOn = [.. subtasks.Where(d => deps[s.Id].Contains(d.Id)).Select(d => d.Id)] })] }, added);
    }
}
