namespace Capataz.Core.Contracts;

/// <summary>
/// Tracks consecutive identical observations of action, result and state. Once the same triple is observed twice in a
/// row it reports a repeat so the caller does not perform a third action; any different triple resets the count.
/// </summary>
public sealed class RequestFingerprint
{
    private (string Action, string Result, string State)? _last;
    private int _count;

    public bool Observe(string action, string result, string state)
    {
        var current = (action, result, state);
        if (_last is { } last && last == current)
        {
            _count++;
        }
        else
        {
            _last = current;
            _count = 1;
        }
        return _count >= 2;
    }
}
