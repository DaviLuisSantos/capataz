namespace Capataz.Core.Jobs;

public sealed record PlanValidationResult(
    bool IsValid,
    Plan? Plan,
    IReadOnlyList<string> Errors,
    IReadOnlyList<AddedDependency> AddedDependencies)
{
    /// <summary>Read-only subtasks taken out of a plan that also had real work (ids as the lead wrote them).</summary>
    public IReadOnlyList<string> DroppedSubtasks { get; init; } = [];

    /// <summary>The subtasks of a refused plan that only explores: what its lead wanted to know before planning. Empty for any other plan.</summary>
    public IReadOnlyList<Subtask> Exploration { get; init; } = [];
}

/// <summary>What a resumed job keeps: its saved plan and the subtasks whose branches are still good.</summary>
/// <param name="Continues">By subtask, the attempt whose partial work is still on the branch, for the next worker to continue.</param>
public sealed record JobResume(
    Plan? Plan, IReadOnlyList<string> Succeeded, IReadOnlyDictionary<string, PriorAttempt>? Continues = null);
