
namespace Capataz.Core.Contracts;

public sealed record JobOrigin(
    string Channel,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    string? Client = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    string? SessionId = null)
{
    /// <summary>The channel of a job an AI client created through <c>capataz mcp</c>.</summary>
    public const string Mcp = "mcp";
}

public sealed record Subtask(
    string Id,
    string Title,
    string Description,
    IReadOnlyList<string> Files,
    IReadOnlyList<string> DependsOn,
    string Acceptance,
    string Worker,
    bool VerifyAlone = true,
    IReadOnlyList<string>? Decisions = null,
    IReadOnlyList<string>? ContextFiles = null);

/// <summary>
/// <paramref name="Atomic"/>: the job is one coupled change (a rename, a signature change used across files) that only
/// compiles as a whole; such a plan must have exactly one subtask.
/// </summary>
/// <remarks>A subtask with <c>VerifyAlone = false</c> does not compile on its own; its build check is skipped and it is
/// verified only at integration, with the job's test command.</remarks>
public sealed record Plan(IReadOnlyList<Subtask> Subtasks, string? Summary = null, bool Atomic = false);

/// <summary>A dependency the validator added because two subtasks declare the same file.</summary>
public sealed record AddedDependency(string Subtask, string DependsOn, string File);

/// <summary>Marks a job as one run of a paired set: the task it is and the arm it runs in.</summary>
public sealed record PairedRun(string Set, string Task, string Arm);

public sealed record CreateJobRequest(
    string? RepoPath,
    string? Prompt,
    string? TestCommand,
    string? BuildCommand,
    IReadOnlyList<string>? AllowedWorkers,
    string? BaseRef,
    bool? PlanOnly,
    bool? ForceClaude = null,
    bool? SkipPlan = null,
    bool? EscalateOnFailure = null,
    string? ContinuesFrom = null,
    bool? Question = null,
    string? Model = null,
    string? Effort = null,
    bool? Review = null,
    int? Race = null,
    bool? ReproTest = null,
    bool? Scout = null,
    /// <summary>The job may wait: it runs when no other job is running and a subscription has quota going unused.</summary>
    bool? Deferrable = null,
    /// <summary>A run of a paired set: never merged on its own and left out of the advisor report.</summary>
    PairedRun? Paired = null,
    string? WorkspaceId = null,
    /// <summary>Chat mode: a conversational run answered by a worker with the workspace MCP servers, possibly with no repository.</summary>
    bool? Chat = null,
    /// <summary>MCP servers the run may use; null keeps the workspace defaults.</summary>
    IReadOnlyList<string>? McpServers = null,
    /// <summary>A chat without a repository: a continuation leaves the folder of its session, and a new session does not take the one of its workspace.</summary>
    bool? DetachRepo = null,
    /// <summary>A change that starts from the checkout also sees what is not committed there; merging it leaves those changes uncommitted.</summary>
    bool? IncludeUncommitted = null,
    /// <summary>Where the job came from: channel (api, mcp, cli), optional client name, optional session id.</summary>
    JobOrigin? Origin = null,
    /// <summary>What the job delivers (see <see cref="JobKinds"/>); null means code.</summary>
    string? Kind = null,
    /// <summary>Accepts a <c>RepoPath</c> that is not a git repository and adopts the folder.</summary>
    bool? AdoptFolder = null);
