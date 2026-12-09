namespace Capataz.Core.Orchestration;

/// <summary>Limits how many auxiliary processes (repair, direct answer, critic) run at once. max &lt;= 0 = no limit.</summary>
public sealed class ProcessSlots(int max)
{
    private readonly SemaphoreSlim? _gate = max > 0 ? new SemaphoreSlim(max, max) : null;

    public async Task<IDisposable> AcquireAsync(CancellationToken ct)
    {
        if (_gate is null) return Lease.None;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        return new Lease(_gate);
    }

    private sealed class Lease(SemaphoreSlim? gate) : IDisposable
    {
        public static readonly Lease None = new(null);
        private int _released;

        public void Dispose()
        {
            if (gate is not null && Interlocked.Exchange(ref _released, 1) == 0) gate.Release();
        }
    }
}
