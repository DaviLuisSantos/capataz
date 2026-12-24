namespace Capataz.Core.Budget;

/// <summary>
/// Judges a usage window by its pace, not by its level alone: quota left at the reset is lost, so the later in the
/// window, the more of it may be used before a worker is discouraged or left out.
/// </summary>
public static class QuotaPace
{
    /// <summary>Points under the pace line below which a window counts as going unused.</summary>
    public const double IdleMargin = 10;

    /// <summary>Fraction of the window already gone, 0 to 1; 0 when its reset or length is unknown or already past.</summary>
    public static double Elapsed(ClaudeUsageWindow window, DateTimeOffset now)
    {
        if (window.ResetsAt is not { } resetsAt || window.Duration is not { } duration || duration <= TimeSpan.Zero)
            return 0;
        var remaining = resetsAt - now;
        return remaining <= TimeSpan.Zero ? 0 : Math.Clamp(1 - remaining / duration, 0, 1);
    }

    /// <summary>
    /// The usage to compare with the warn and avoid levels: what was used, less the slack earned by the time gone. The
    /// slack grows linearly to <paramref name="ceilingPercent"/> − <paramref name="avoidAtPercent"/> at the reset, so at
    /// the start the levels are the configured ones and at the end a worker is only left out at the ceiling.
    /// </summary>
    public static double PacedPercent(ClaudeUsageWindow window, DateTimeOffset now, double avoidAtPercent, double ceilingPercent) =>
        window.UsedPercent - Elapsed(window, now) * Math.Max(0, ceilingPercent - avoidAtPercent);

    /// <summary>True when, at this pace, more than <see cref="IdleMargin"/> points of the window would be left at its reset.</summary>
    public static bool UnderPace(ClaudeUsageWindow window, DateTimeOffset now)
    {
        var elapsed = Elapsed(window, now);
        return elapsed > 0 && window.UsedPercent < 100 * elapsed - IdleMargin;
    }

    /// <summary>
    /// True when the windows of a worker, together, would leave quota unused: at least one is under pace and none of the others
    /// presses. A window nobody used yet does not press: its provider only starts counting it at the first call, so its reset
    /// keeps moving ahead and it would never be under pace by itself.
    /// </summary>
    public static bool Idle(IReadOnlyCollection<ClaudeUsageWindow> windows, DateTimeOffset now) =>
        windows.Any(w => UnderPace(w, now)) && windows.All(w => w.UsedPercent <= 0 || UnderPace(w, now));
}
