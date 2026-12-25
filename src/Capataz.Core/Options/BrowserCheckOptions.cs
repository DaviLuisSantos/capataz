namespace Capataz.Core;

/// <summary>Checks of a delivered page in the installed Edge or Chrome.</summary>
public sealed class BrowserCheckOptions
{
    /// <summary>Opens the preview of a delivery in a browser and checks it; off by default.</summary>
    public bool Enabled { get; set; }

    /// <summary>Browser program; null/empty = look for Edge or Chrome on this machine.</summary>
    public string? Executable { get; set; }

    /// <summary>Seconds to wait for the preview server to answer.</summary>
    public int StartTimeoutSeconds { get; set; } = 60;

    /// <summary>Seconds to wait for one page to load.</summary>
    public int PageTimeoutSeconds { get; set; } = 20;

    /// <summary>Sends the screenshots to the visual critic.</summary>
    public bool VisualCritic { get; set; }

    /// <summary>A console error or an uncaught exception of a page fails the delivery, which then goes to repair; off by default.</summary>
    public bool FailOnConsoleError { get; set; }

    /// <summary>A response with status 500 or more fails the delivery, which then goes to repair; off by default.</summary>
    public bool FailOnHttp5xx { get; set; }
}
