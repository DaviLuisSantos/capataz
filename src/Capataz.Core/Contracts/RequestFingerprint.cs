namespace Capataz.Core.Contracts;

/// <summary>Bounded history of completed actions. Arguments and results never leave the attempt.</summary>
public sealed class RequestFingerprint(int consecutive = 2)
{
    private readonly Queue<(string Action, string Result, string State)> _history = new();

    public bool Observe(string action, string result, string state)
    {
        var digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(result));
        _history.Enqueue((action, Convert.ToHexString(digest), state));
        if (_history.Count > 12)
            _history.Dequeue();
        var items = _history.ToArray();
        for (var period = 1; period <= 4; period++)
        {
            var count = period == 1 ? consecutive : 3 * period;
            var start = items.Length - count;
            if (start >= 0 && items.AsSpan(start + period).SequenceEqual(items.AsSpan(start, count - period)))
                return true;
        }
        return false;
    }
}
