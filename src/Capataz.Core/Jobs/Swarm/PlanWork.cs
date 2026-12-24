using Capataz.Core.Contracts;

namespace Capataz.Core.Jobs;

/// <summary>How much of a plan can run at the same time.</summary>
public static class PlanWork
{
    /// <summary>The work of all the subtasks and of the longest chain of dependencies, in the unit of <paramref name="cost"/>. The plan has no cycle.</summary>
    public static (double Work, double Chain) Of(Plan plan, Func<Subtask, double> cost)
    {
        var byId = plan.Subtasks.ToDictionary(s => s.Id);
        var chains = new Dictionary<string, double>();
        double Chain(string id) => chains.TryGetValue(id, out var known) ? known
            : chains[id] = cost(byId[id]) + byId[id].DependsOn.Where(byId.ContainsKey).Select(Chain).DefaultIfEmpty(0).Max();
        return (plan.Subtasks.Sum(cost), plan.Subtasks.Select(s => Chain(s.Id)).DefaultIfEmpty(0).Max());
    }
}
