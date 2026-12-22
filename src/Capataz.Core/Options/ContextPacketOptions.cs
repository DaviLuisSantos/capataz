namespace Capataz.Core;

/// <summary>The files of a subtask copied into its worker prompt.</summary>
public sealed class ContextPacketOptions
{
    /// <summary>Puts the contents of the files a subtask touches into its prompt.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Maximum characters of the whole context packet.</summary>
    public int MaxChars { get; set; } = 32000;

    /// <summary>Maximum characters read from one file of the context packet.</summary>
    public int MaxFileChars { get; set; } = 12000;
}
