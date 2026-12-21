namespace Capataz.Core.Workers;

/// <summary>A sliding one-minute window that caps how many requests a provider gets.</summary>
public sealed class RequestRateWindow(TimeProvider time)
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    /// <summary>Timestamps of the requests sent inside the current window, oldest first.</summary>
    private readonly Queue<long> _sent = new();

    /// <summary>Takes a slot; false when <paramref name="perMinute"/> requests already went out in the last minute. 0 or less = no limit.</summary>
    public bool TryTake(int perMinute)
    {
        if (perMinute <= 0)
            return true;

        lock (_sent)
        {
            while (_sent.Count > 0 && time.GetElapsedTime(_sent.Peek()) >= Window)
                _sent.Dequeue();

            if (_sent.Count >= perMinute)
                return false;

            _sent.Enqueue(time.GetTimestamp());
            return true;
        }
    }
}
