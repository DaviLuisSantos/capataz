namespace Capataz.Core.Jobs;

public sealed record Subtask(
    string Id,
    string Title,
    string Description,
    IReadOnlyList<string> Files,
    IReadOnlyList<string> DependsOn,
    string Acceptance,
    string Worker);

public sealed record Plan(IReadOnlyList<Subtask> Subtasks, string? Summary = null);

/// <summary>A dependency the validator added because two subtasks declare the same file.</summary>
public sealed record AddedDependency(string Subtask, string DependsOn, string File);

public sealed record PlanValidationResult(
    bool IsValid,
    Plan? Plan,
    IReadOnlyList<string> Errors,
    IReadOnlyList<AddedDependency> AddedDependencies);

public sealed record CreateJobRequest(
    string? RepoPath,
    string? Prompt,
    string? TestCommand,
    string? BuildCommand,
    IReadOnlyList<string>? AllowedWorkers,
    string? BaseRef,
    bool? PlanOnly,
    bool? ForceClaude = null,
    bool? SkipPlan = null);
