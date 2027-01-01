namespace Capataz.Core;

public sealed class BackupOptions
{
    /// <summary>Schedule automatic data backups.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Hours between successful backups.</summary>
    public int IntervalHours { get; set => field = Math.Max(1, value); } = 24;

    /// <summary>Number of regular backups to retain, at least one.</summary>
    public int Keep { get; set => field = Math.Max(1, value); } = 7;

    /// <summary>Destination directory. Empty uses the backups folder under the data directory.</summary>
    public string Directory { get; set; } = "";
}
