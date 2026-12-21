namespace Capataz.Core.Jobs;

public sealed record PlanValidationResult(
    bool IsValid,
    Plan? Plan,
    IReadOnlyList<string> Errors,
    IReadOnlyList<AddedDependency> AddedDependencies)
{
    /// <summary>Read-only subtasks taken out of a plan that also had real work (ids as the lead wrote them).</summary>
    public IReadOnlyList<string> DroppedSubtasks { get; init; } = [];
}

/// <summary>What a resumed job keeps: its saved plan and the subtasks whose branches are still good.</summary>
public sealed record JobResume(Plan? Plan, IReadOnlyList<string> Succeeded);
