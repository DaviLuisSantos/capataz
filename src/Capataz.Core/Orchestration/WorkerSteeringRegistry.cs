using System.Collections.Concurrent;
using Capataz.Core.Workers;

namespace Capataz.Core.Orchestration;

/// <summary>The steering of every task whose worker is running right now, by task id.</summary>
public sealed class WorkerSteeringRegistry
{
    private readonly ConcurrentDictionary<string, WorkerSteering> _byTask = new(StringComparer.Ordinal);

    /// <summary>Opens the steering of a task whose worker is about to run.</summary>
    public WorkerSteering Open(string taskId)
    {
        var steering = new WorkerSteering();
        _byTask[taskId] = steering;
        return steering;
    }

    /// <summary>Closes and forgets the steering of a task (its worker no longer runs).</summary>
    public void Close(string taskId, WorkerSteering steering)
    {
        steering.Close();
        _byTask.TryRemove(new KeyValuePair<string, WorkerSteering>(taskId, steering));
    }

    /// <summary>Sends a correction to the task's running worker: the method that applies it, or null when none runs.</summary>
    public string? Steer(string taskId, string text) =>
        _byTask.TryGetValue(taskId, out var steering) ? steering.Post(text) : null;

    /// <summary>The same, but null when the running worker would have to start again to take it.</summary>
    public string? SteerLive(string taskId, string text) =>
        _byTask.TryGetValue(taskId, out var steering) ? steering.PostLive(text) : null;

    /// <summary>Whether the task's worker is running (and so can be steered).</summary>
    public bool IsRunning(string taskId) => _byTask.ContainsKey(taskId);
}
