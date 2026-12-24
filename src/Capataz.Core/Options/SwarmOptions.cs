namespace Capataz.Core;

/// <summary>A job whose plan was split in several subtasks.</summary>
public sealed class SwarmOptions
{
    /// <summary>Delivers the subtasks that succeeded when others failed; the job ends as partial, is never merged on its own and can be resumed.</summary>
    public bool PartialDelivery { get; set; }
}
