namespace Capataz.Core;

/// <summary>A second model call started when the first is slow.</summary>
public sealed class HedgeOptions
{
    /// <summary>Starts a second model call when the first is slow, and keeps the first good answer.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Seconds without an answer before the second call starts.</summary>
    public int AfterSeconds { get; set; } = 7;
}
