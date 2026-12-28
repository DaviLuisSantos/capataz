namespace Capataz.Core;

/// <summary>What a job is told about the other sessions of its project.</summary>
public sealed class SessionOptions
{
    /// <summary>Lists in the prompts the jobs running on the same repository and the ones that finished recently.</summary>
    public bool Board { get; set; } = true;

    /// <summary>Maximum characters of that list in one prompt.</summary>
    public int MaxChars { get; set; } = 1500;

    /// <summary>How many hours a finished job stays in the list.</summary>
    public int RecentHours { get; set; } = 72;
}
