namespace Capataz.Core;

/// <summary>Limits and retention of the files jobs keep in the artifact store.</summary>
public sealed class ArtifactOptions
{
    /// <summary>Largest file kept, in MB.</summary>
    public int MaxFileMb { get; set; } = 500;

    /// <summary>Most a single job keeps, in MB.</summary>
    public int MaxJobMb { get; set; } = 2048;

    /// <summary>Most the whole store keeps, in GB.</summary>
    public int MaxTotalGb { get; set; } = 20;

    /// <summary>Days intermediate files are kept; 0 = forever.</summary>
    public int KeepIntermediateDays { get; set; } = 7;

    /// <summary>Days preview files are kept; 0 = forever.</summary>
    public int KeepPreviewDays { get; set; } = 30;

    /// <summary>Days final files are kept; 0 = forever.</summary>
    public int KeepFinalDays { get; set; }
}
