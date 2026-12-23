namespace Capataz.Core;

/// <summary>Limits of the verification stages of a job.</summary>
public sealed class CheckOptions
{
    /// <summary>Times the findings of a check go back to the worker to be fixed.</summary>
    public int MaxRepairRounds { get; set; } = 3;

    /// <summary>Longest a verification stage may run, in seconds.</summary>
    public int StageTimeoutSeconds { get; set; } = 300;

    /// <summary>Longest the final render may run, in seconds.</summary>
    public int RenderTimeoutSeconds { get; set; } = 1800;

    /// <summary>Size of the check stills relative to the video (1 = full size).</summary>
    public double StillScale { get; set; } = 0.5;

    /// <summary>Most stills rendered for checking.</summary>
    public int MaxStills { get; set; } = 40;

    /// <summary>Frames put into the contact sheet.</summary>
    public int ContactSheetFrames { get; set; } = 9;

    /// <summary>
    /// Rules of the HyperFrames geometry check whose warnings block, being defects a viewer sees; empty promotes none.
    /// </summary>
    public List<string> PromoteWarnings { get; set; } = ["motion_frozen", "sweep_static", "canvas_overflow", "panel_out_of_canvas"];
}
