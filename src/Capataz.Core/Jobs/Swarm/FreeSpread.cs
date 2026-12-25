namespace Capataz.Core.Jobs;

/// <summary>
/// Which allowance each running subtask of a split job uses, so that the free ones share the work: a lead names the cheapest worker for
/// every subtask, and then one slow or refused provider holds the whole job.
/// </summary>
public sealed class FreeSpread
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _running = new(StringComparer.Ordinal);

    /// <summary>Gives the subtask the worker whose allowance fewest running subtasks use; the first of them on a tie.</summary>
    /// <param name="workers">Those that can take it, the planned one first, each with the allowance it spends.</param>
    public string Take(string subtaskId, IReadOnlyList<(string Worker, string Source)> workers)
    {
        lock (_gate)
        {
            _running.Remove(subtaskId);
            var least = workers.MinBy(w => _running.Values.Count(s => string.Equals(s, w.Source, StringComparison.OrdinalIgnoreCase)));
            _running[subtaskId] = least.Source;
            return least.Worker;
        }
    }

    /// <summary>The subtask ended, or changed to a worker chosen in another way.</summary>
    public void Give(string subtaskId)
    {
        lock (_gate)
            _running.Remove(subtaskId);
    }
}
