namespace Capataz.Core.Jobs;

/// <param name="Until">After it, somebody else may take the resources.</param>
public sealed record ResourceHold(string Id, string Repo, IReadOnlyList<string> Resources, DateTimeOffset Until);

/// <summary>
/// Who is using each of the <c>exclusiveResources</c> of a repository, over every job. A subtask takes all it needs at once, so two
/// of them never wait for each other, and gives them back when its run ends, however it ends. A run that hangs loses them at the
/// end of its time. Kept in memory: after a restart nobody holds anything.
/// </summary>
public sealed class ResourceReservations(TimeProvider time)
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Repo, string Resource), ResourceHold> _held = [];
    private TaskCompletionSource _released = NewSignal();

    /// <summary>Null when one of the resources is in use.</summary>
    public ResourceHold? TryTake(string repo, IReadOnlyCollection<string> resources, TimeSpan lasts) => Take(repo, resources, lasts).Hold;

    /// <summary>Waits until the resources are free or the time of who has them ends.</summary>
    public async Task<ResourceHold> TakeAsync(string repo, IReadOnlyCollection<string> resources, TimeSpan lasts, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (hold, released, free) = Take(repo, resources, lasts);
            if (hold is not null)
                return hold;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var wait = free - time.GetUtcNow();
            await Task.WhenAny(released, Task.Delay(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, time, stop.Token)).ConfigureAwait(false);
            await stop.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>More time for who still has them; false when somebody took one of them meanwhile.</summary>
    public bool Renew(ResourceHold hold, TimeSpan lasts)
    {
        lock (_gate)
        {
            if (!hold.Resources.All(r => _held.TryGetValue((hold.Repo, r), out var now) && now.Id == hold.Id))
                return false;
            foreach (var resource in hold.Resources)
                _held[(hold.Repo, resource)] = hold with { Until = time.GetUtcNow() + lasts };
            return true;
        }
    }

    /// <summary>Releasing twice, or what another one holds by now, does nothing.</summary>
    public void Release(ResourceHold hold)
    {
        TaskCompletionSource signal;
        lock (_gate)
        {
            foreach (var resource in hold.Resources)
                if (_held.TryGetValue((hold.Repo, resource), out var now) && now.Id == hold.Id)
                    _held.Remove((hold.Repo, resource));
            signal = _released;
            _released = NewSignal();
        }
        signal.TrySetResult();
    }

    private (ResourceHold? Hold, Task Released, DateTimeOffset Free) Take(string repo, IReadOnlyCollection<string> resources, TimeSpan lasts)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            var busy = resources.Select(r => _held.GetValueOrDefault((repo, r))).Where(h => h is not null && h.Until > now).ToList();
            if (busy.Count > 0)
                return (null, _released.Task, busy.Min(h => h!.Until));
            var hold = new ResourceHold(Guid.NewGuid().ToString("N"), repo, [.. resources], now + lasts);
            foreach (var resource in hold.Resources)
                _held[(repo, resource)] = hold;
            return (hold, _released.Task, hold.Until);
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
