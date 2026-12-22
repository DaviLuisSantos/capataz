namespace Capataz.Core;

/// <summary>Jobs on folders that are not git repositories.</summary>
public sealed class PlainFolderOptions
{
    /// <summary>Accepts jobs on a folder that is not a git repository, keeping its history in the data directory.</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>Most files a folder may have to be adopted.</summary>
    public int MaxFiles { get; set; } = 20000;

    /// <summary>Files above this size, in MB, are left out of the folder's history.</summary>
    public int MaxTrackedFileMb { get; set; } = 50;
}
