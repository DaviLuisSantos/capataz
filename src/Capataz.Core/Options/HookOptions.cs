namespace Capataz.Core;

/// <summary>Commands a repository asks to run at points of a job (<c>.capataz.json</c>).</summary>
public sealed class HookOptions
{
    /// <summary>Runs the hooks a repository declares; off by default.</summary>
    public bool Enabled { get; set; }

    /// <summary>Seconds a hook may run when it does not set its own limit.</summary>
    public int DefaultTimeoutSeconds { get; set; } = 120;
}
