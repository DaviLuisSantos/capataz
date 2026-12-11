namespace Capataz.Core.Orchestration;

/// <summary>
/// Limits how many auxiliary processes (repair, direct answer, critic) run at once. max &lt;= 0 = no limit.
/// The limit can change while leases are held: lowering it never revokes one, it only makes new acquisitions wait.
/// </summary>
public sealed class ProcessSlots(int max)
{
    private readonly object _gate = new();
    private readonly LinkedList<TaskCompletionSource> _waiters = new();
    private int _limit = Math.Max(0, max);
    private int _inUse;

    /// <summary>The current limit; 0 = no limit.</summary>
    public int Limit
    {
        get { lock (_gate) return _limit; }
    }

    /// <summary>How many leases are active.</summary>
    public int InUse
    {
        get { lock (_gate) return _inUse; }
    }

    /// <summary>Changes the limit (&lt;= 0 = no limit). Raising it releases waiters in arrival order.</summary>
    public void SetLimit(int limit)
    {
        lock (_gate)
        {
            _limit = Math.Max(0, limit);
            AdmitWaiters();
        }
    }

    public async Task<IDisposable> AcquireAsync(CancellationToken ct)
    {
        LinkedListNode<TaskCompletionSource> waiter;
        lock (_gate)
        {
            // Without a limit the token is not looked at: there is nothing to wait for.
            if (_limit > 0)
                ct.ThrowIfCancellationRequested();
            if (HasRoom)
            {
                _inUse++;
                return new Lease(this);
            }
            waiter = _waiters.AddLast(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        using (ct.UnsafeRegister((_, token) => Abandon(waiter, token), null))
            await waiter.Value.Task.ConfigureAwait(false);
        return new Lease(this);
    }

    private bool HasRoom => _limit == 0 || _inUse < _limit;

    /// <summary>Callers hold the lock. The slot is counted here, before the waiter resumes.</summary>
    private void AdmitWaiters()
    {
        while (HasRoom && _waiters.First is { } waiter)
        {
            _waiters.RemoveFirst();
            _inUse++;
            waiter.Value.SetResult();
        }
    }

    private void Abandon(LinkedListNode<TaskCompletionSource> waiter, CancellationToken ct)
    {
        lock (_gate)
        {
            // Already admitted: the caller gets the lease and releases it as usual.
            if (waiter.List is null)
                return;
            _waiters.Remove(waiter);
            waiter.Value.SetCanceled(ct);
        }
    }

    private void Release()
    {
        lock (_gate)
        {
            _inUse--;
            AdmitWaiters();
        }
    }

    private sealed class Lease(ProcessSlots owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) owner.Release();
        }
    }
}
