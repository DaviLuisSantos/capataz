namespace Capataz.Core.Jobs;

public sealed record PlanValidationResult(
    bool IsValid,
    Plan? Plan,
    IReadOnlyList<string> Errors,
    IReadOnlyList<AddedDependency> AddedDependencies);

/// <summary>What a resumed job keeps: its saved plan and the subtasks whose branches are still good.</summary>
public sealed record JobResume(Plan? Plan, IReadOnlyList<string> Succeeded);
