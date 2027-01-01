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

    /// <summary>Frames put into each contact sheet: a film gets two of them, the rest one.</summary>
    public int ContactSheetFrames { get; set; } = 9;

    /// <summary>
    /// Rules of the HyperFrames geometry check whose warnings block, being defects a viewer sees; empty promotes none.
    /// </summary>
    public List<string> PromoteWarnings { get; set; } = ["motion_frozen", "sweep_static", "canvas_overflow", "panel_out_of_canvas"];

    /// <summary>The search for facts nobody gave in what a document says.</summary>
    public FactualAuditOptions FactualAudit { get; set; } = new();
}

/// <summary>
/// The severity of each group of facts that no source has: "blocking" sends it to a repair, "warning" only shows it, "off" ignores it.
/// The list of the figures (not dates or times) found nowhere is only a note, which no repair reads, unless figures block.
/// </summary>
public sealed class FactualAuditOptions
{
    /// <summary>Off when a delivery may hold made-up content, as in a template or a fictional example.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>E-mails, addresses of sites and phone numbers.</summary>
    public string Contacts { get; set; } = "blocking";

    /// <summary>Dates, times, amounts of money and other figures: they may follow from what was given, which no check can tell.</summary>
    public string DatesAndNumbers { get; set; } = "warning";
}
