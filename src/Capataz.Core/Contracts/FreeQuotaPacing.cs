namespace Capataz.Core.Contracts;

/// <summary>When a refusal of the free quota is worth waiting out instead of failing.</summary>
public static class FreeQuotaPacing
{
    /// <summary>A per-minute window or the cooldown after a 429 ends within this; a daily limit does not.</summary>
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(90);

    /// <summary>How long until the request may be tried again; null when it is not a matter of a minute.</summary>
    public static TimeSpan? WaitOf(FreeQuotaGateResult gate, TimeProvider time)
    {
        if (gate.Allowed || gate.RetryAt is not { } at)
            return null;
        var wait = at - time.GetUtcNow();
        if (wait > Longest)
            return null;
        // A little past the instant, so the oldest request is really out of the window.
        return (wait > TimeSpan.Zero ? wait : TimeSpan.Zero) + TimeSpan.FromMilliseconds(100);
    }
}
