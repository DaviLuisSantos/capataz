using Capataz.Core.Workspaces;

namespace Capataz.Core.Jobs;

/// <summary>
/// Holds the jobs of a paused project before they call any model. When the project goes on they leave one at a time, the
/// oldest first: each waits for the one before it to end.
/// </summary>
public sealed class ProjectGate(IWorkspaceStore workspaces, JobRunnerHost host, JobAdmission admission, TimeProvider time)
{
    /// <summary>The reasons of job.deferred and job.ready.</summary>
    public const string Paused = "project_paused", Resumed = "project_resumed";

    public const string Refusal = "The project is paused: resume it first.";

    private readonly object _sync = new();
    private readonly Dictionary<string, Line> _lines = new(StringComparer.Ordinal);
    private TaskCompletionSource _changed = NewSignal();
    private int _reactivations;

    /// <summary>How many times a project went on again: who put work off because of a pause looks at it.</summary>
    public int Reactivations => Volatile.Read(ref _reactivations);

    private sealed record Place(string JobId, DateTimeOffset Since);

    private sealed class Line
    {
        public List<Place> Places { get; } = [];
        public string? Last { get; set; }
        /// <summary>The last one that left is still being started, so the host does not run it yet.</summary>
        public bool Starting { get; set; }
    }

    public async Task<bool> IsPausedAsync(string? workspaceId, CancellationToken ct) =>
        !string.IsNullOrWhiteSpace(workspaceId)
        && (await workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false))?.Workspace.IsPaused(time.GetUtcNow()) == true;

    /// <summary>Whether a paused project has <paramref name="repoPath"/> as its folder.</summary>
    public async Task<bool> IsRepoPausedAsync(string repoPath, CancellationToken ct)
    {
        static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        var now = time.GetUtcNow();
        return (await workspaces.ListAsync(ct: ct).ConfigureAwait(false)).Any(w => w.Workspace.IsPaused(now)
            && !string.IsNullOrWhiteSpace(w.Workspace.RepoPath)
            && string.Equals(Full(w.Workspace.RepoPath), Full(repoPath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
    }

    public void CountReactivation() => Interlocked.Increment(ref _reactivations);

    /// <summary>The pause of a project changed: the jobs held look at it again.</summary>
    public void Changed()
    {
        lock (_sync)
            Signal();
    }

    /// <summary>
    /// Null when the project is not paused. Otherwise waits for it to go on and for the turn of the job; the turn is disposed
    /// once the host runs the job (or it will not run), and only then does the next one look at it.
    /// </summary>
    /// <param name="since">When the job was asked for: the order they leave in.</param>
    /// <param name="held">It was already held: it takes its place in the line even when the project goes on.</param>
    public async Task<IDisposable?> WaitAsync(
        string jobId, string? workspaceId, DateTimeOffset since, bool held, Func<Task>? onWaiting, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workspaceId) || (!held && !await IsPausedAsync(workspaceId, ct).ConfigureAwait(false)))
            return null;

        // It does nothing meanwhile: it must not hold back a deferrable job of another project, nor a restart.
        using var waiting = host.IsRunning(jobId) ? admission.Hold(jobId) : null;
        var place = new Place(jobId, since);
        Line line;
        lock (_sync)
        {
            if (!_lines.TryGetValue(workspaceId, out line!))
                _lines[workspaceId] = line = new Line();
            var at = line.Places.FindIndex(p => p.Since > since);
            line.Places.Insert(at < 0 ? line.Places.Count : at, place);
        }
        try
        {
            if (onWaiting is not null)
                await onWaiting().ConfigureAwait(false);
            while (true)
            {
                Task changed;
                lock (_sync)
                    changed = _changed.Task;
                var before = Task.CompletedTask;
                if (!await IsPausedAsync(workspaceId, ct).ConfigureAwait(false))
                {
                    lock (_sync)
                    {
                        if (line.Places[0] == place && !line.Starting)
                        {
                            // One that left and is held again, by a second pause, is in the line: nobody waits for it to end.
                            before = line.Last is { } last && line.Places.All(p => p.JobId != last)
                                ? host.WhenEnded(last) : Task.CompletedTask;
                            if (before.IsCompleted)
                            {
                                (line.Last, line.Starting) = (jobId, true);
                                return new Turn(this, line);
                            }
                        }
                    }
                }
                await (before.IsCompleted ? changed : Task.WhenAny(changed, before)).WaitAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_sync)
            {
                line.Places.Remove(place);
                Signal();
            }
        }
    }

    private sealed class Turn(ProjectGate owner, Line line) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._sync)
            {
                line.Starting = false;
                owner.Signal();
            }
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Under the lock.
    private void Signal()
    {
        _changed.TrySetResult();
        _changed = NewSignal();
    }
}
