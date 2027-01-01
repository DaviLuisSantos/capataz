
namespace Capataz.Core.Contracts;

public sealed record JobOrigin(
    string Channel,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    string? Client = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    string? SessionId = null,
    /// <summary>What outside Capataz the job came from (the address of a GitHub issue); null for the other jobs.</summary>
    string? Reference = null)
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
    IReadOnlyList<string>? ContextFiles = null,
    /// <summary>The lead could not open the repository: <c>Files</c> is where to start, not the limit of the change.</summary>
    bool FilesGuessed = false,
    string? Model = null,
    string? Effort = null,
    string? RolePrompt = null,
    string? Assignee = null,
    string? Kind = null,
    string? Objective = null,
    IReadOnlyList<string>? InScope = null,
    string? Verify = null);

/// <summary>
/// <paramref name="Atomic"/>: the job is one coupled change (a rename, a signature change used across files) that only
/// compiles as a whole; such a plan must have exactly one subtask.
/// </summary>
/// <remarks>A subtask with <c>VerifyAlone = false</c> does not compile on its own; its build check is skipped and it is
/// verified only at integration, with the job's test command.</remarks>
public sealed record Plan(IReadOnlyList<Subtask> Subtasks, string? Summary = null, bool Atomic = false);

/// <summary>Optional changes applied when approving a saved plan.</summary>
public sealed record SubtaskOverride(string? Worker = null, string? Model = null, string? Effort = null,
    string? RolePrompt = null, IReadOnlyList<string>? DependsOn = null);

/// <summary>A dependency added because two subtasks declare the same file, files of one resource (migrations, a lockfile) or files that always change together.</summary>
/// <param name="Coupled">The file of <paramref name="Subtask"/> that goes with <paramref name="File"/>; null when it is the same one.</param>
public sealed record AddedDependency(string Subtask, string DependsOn, string File, string? Coupled = null);

/// <summary>Marks a job as one run of a paired set: the task it is and the arm it runs in.</summary>
public sealed record PairedRun(string Set, string Task, string Arm);

/// <summary>A subtask of a plan that comes from the caller; a null <paramref name="Worker"/> is what the router picks.</summary>
public sealed record CallerSubtaskRequest(string? Id, string? Title, string? Description,
    IReadOnlyList<string>? Files = null, IReadOnlyList<string>? DependsOn = null, string? Acceptance = null,
    string? Worker = null, bool? VerifyAlone = null, IReadOnlyList<string>? Decisions = null, IReadOnlyList<string>? ContextFiles = null,
    string? Model = null, string? Effort = null, string? RolePrompt = null, string? Assignee = null,
    string? Kind = null, string? Objective = null, IReadOnlyList<string>? InScope = null, string? Verify = null);

public sealed record CallerPlanRequest(IReadOnlyList<CallerSubtaskRequest>? Subtasks, string? Summary = null, bool? Atomic = null);

/// <summary>What the caller already decided. <paramref name="Plan"/> has its workers filled in.</summary>
public sealed record CallerSpec(IReadOnlyList<string>? Files = null, IReadOnlyList<string>? ContextFiles = null,
    IReadOnlyList<string>? Decisions = null, string? Acceptance = null, Plan? Plan = null);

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
    bool? AdoptFolder = null,
    /// <summary>Files the caller says the change touches.</summary>
    IReadOnlyList<string>? Files = null,
    /// <summary>Files the worker should read.</summary>
    IReadOnlyList<string>? ContextFiles = null,
    IReadOnlyList<string>? Decisions = null,
    string? Acceptance = null,
    /// <summary>A plan written by the caller.</summary>
    CallerPlanRequest? Plan = null,
    /// <summary>Existing test files the request changes on purpose: they are verified as the branch has them, every other one as it was.</summary>
    IReadOnlyList<string>? TestsMayChange = null,
    /// <summary>One of <see cref="SwarmModes"/>, for this job; null keeps the configuration.</summary>
    string? Swarm = null,
    string? Profile = null,
    string? Approval = null,
    /// <summary>Allows read-only chat or question runs to search the web when the server enables <c>ClaudeWorker:AllowWebSearch</c>.</summary>
    bool? WebSearch = null,
    /// <summary>Optional stable identifier for retries of the same submission within 24 hours, by the channel that created it.</summary>
    string? IdempotencyKey = null,
    /// <summary>Ids of the jobs this one waits for before it starts.</summary>
    IReadOnlyList<string>? WaitFor = null,
    /// <summary>What each of them must reach: completed (the default), verified or merged.</summary>
    string? WaitUntil = null,
    /// <summary>
    /// The first request of a conversation this one is another version of (redone, or with the question edited). It only
    /// puts both in the same conversation: nothing of that job reaches this one.
    /// </summary>
    string? VersionOf = null);
