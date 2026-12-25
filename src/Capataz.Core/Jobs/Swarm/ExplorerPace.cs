namespace Capataz.Core.Jobs;

/// <summary>How long the explorers of a job wait for one another.</summary>
public static class ExplorerPace
{
    /// <summary>
    /// Once one of them ended with something, the others get as long as it took; once most did, half of the time that took. Never less than this.
    /// </summary>
    private static readonly TimeSpan MinGrace = TimeSpan.FromSeconds(30);

    /// <summary>When the explorers still running are stopped, counted from the start, after one more of them ended with something.</summary>
    /// <param name="useful">How many did, this one included.</param>
    /// <param name="until">When they would be stopped without it: the answer is never later.</param>
    public static TimeSpan StopAt(TimeSpan elapsed, int useful, int explorers, TimeSpan until)
    {
        var grace = useful > explorers / 2 ? elapsed / 2 : elapsed;
        var at = elapsed + (grace > MinGrace ? grace : MinGrace);
        return at < until ? at : until;
    }
}
