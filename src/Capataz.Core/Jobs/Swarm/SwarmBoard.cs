using Capataz.Core.Contracts;

namespace Capataz.Core.Jobs;

/// <summary>
/// Where each subtask of a job stands while it runs. One board per job, in memory, written only by the loop of
/// <see cref="JobScheduler"/>: a start cannot be refused, and what did not end shows up in <see cref="Unfinished"/>.
/// </summary>
public sealed class SwarmBoard
{
    private enum State { Pending, Running, Succeeded, Failed, Skipped }

    private Plan _plan;
    private IReadOnlyList<string> _priority;
    private readonly Dictionary<string, State> _states;

    /// <param name="priority">The ids of the plan in the order the ready ones start.</param>
    /// <param name="alreadySucceeded">Subtasks of a resumed job that finished before it stopped.</param>
    public SwarmBoard(Plan plan, IReadOnlyList<string> priority, IReadOnlyCollection<string>? alreadySucceeded = null)
    {
        _plan = plan;
        _priority = priority;
        _states = plan.Subtasks.ToDictionary(s => s.Id, s => alreadySucceeded?.Contains(s.Id) == true ? State.Succeeded : State.Pending);
    }

    /// <summary>In the order of the plan, as the lists below.</summary>
    public IReadOnlyList<string> Completed => In(State.Succeeded);

    public IReadOnlyList<string> Pending => In(State.Pending);

    /// <summary>Neither succeeded, failed nor skipped: a job that ends with any of them did not do its plan.</summary>
    public IReadOnlyList<string> Unfinished => In(State.Pending, State.Running);

    /// <summary>What the job did not deliver, whatever the reason.</summary>
    public IReadOnlyList<string> Missing => In(State.Pending, State.Running, State.Failed, State.Skipped);

    /// <summary>The pending subtasks whose dependencies all succeeded, the first to start first.</summary>
    public IReadOnlyList<string> Ready()
    {
        var byId = _plan.Subtasks.ToDictionary(s => s.Id);
        return [.. _priority.Where(id => _states[id] == State.Pending && byId[id].DependsOn.All(Succeeded))];
    }

    public bool IsPending(string id) => _states.GetValueOrDefault(id, State.Failed) == State.Pending;

    public bool Succeeded(string id) => _states.GetValueOrDefault(id, State.Failed) == State.Succeeded;

    /// <summary>It failed or will not run: nothing may wait for it.</summary>
    public bool Lost(string id) => _states.GetValueOrDefault(id, State.Pending) is State.Failed or State.Skipped;

    /// <summary>It ended, well or not, or will not run.</summary>
    public bool Ended(string id) => _states.GetValueOrDefault(id, State.Failed) is State.Succeeded or State.Failed or State.Skipped;

    public void Start(string id) => _states[id] = State.Running;

    public void Succeed(string id) => _states[id] = State.Succeeded;

    /// <summary>Returns the pending subtasks that needed it, directly or not: they can no longer run.</summary>
    public IReadOnlyList<string> Fail(string id)
    {
        _states[id] = State.Failed;
        return DependentsOf(id);
    }

    /// <summary>The pending subtasks that need it, directly or not.</summary>
    public IReadOnlyList<string> DependentsOf(string id)
    {
        var dead = new HashSet<string> { id };
        // Until a pass adds nobody: the plan may list a subtask before the one it depends on.
        for (var before = 0; before != dead.Count;)
        {
            before = dead.Count;
            dead.UnionWith(_plan.Subtasks.Where(s => s.DependsOn.Any(dead.Contains)).Select(s => s.Id).ToList());
        }
        dead.Remove(id);
        return [.. Pending.Where(dead.Contains)];
    }

    public void Skip(string id) => _states[id] = State.Skipped;

    /// <summary>
    /// Goes on with <paramref name="plan"/>: its new subtasks are pending and the ones it already had stay as they are.
    /// </summary>
    /// <param name="again">A subtask that ended and has more to do.</param>
    public void Amend(Plan plan, IReadOnlyList<string> priority, string? again = null)
    {
        _plan = plan;
        _priority = priority;
        foreach (var s in plan.Subtasks)
            _states.TryAdd(s.Id, State.Pending);
        if (again is not null)
            _states[again] = State.Pending;
    }

    /// <summary>Where each subtask stands, in the word the lead reads.</summary>
    public IReadOnlyDictionary<string, string> Describe() =>
        _plan.Subtasks.ToDictionary(s => s.Id, s => _states[s.Id] switch
        {
            State.Succeeded => "done",
            State.Running => "running",
            State.Failed => "failed",
            State.Skipped => "will not run",
            _ => "pending",
        });

    private List<string> In(params State[] states) => [.. _plan.Subtasks.Select(s => s.Id).Where(id => states.Contains(_states[id]))];
}
