namespace Capataz.Core.Workspaces;

/// <summary>Valid default modes for a workspace.</summary>
public static class WorkspaceModes
{
    public const string Code = "code";
    public const string Chat = "chat";

    public static bool IsValid(string? value) =>
        string.Equals(value, Code, StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, Chat, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Valid memory isolation modes for a workspace.</summary>
public static class WorkspaceMemoryModes
{
    public const string Inherit = "inherit";
    public const string ProjectOnly = "project_only";

    public static bool IsValid(string? value) =>
        string.Equals(value, Inherit, StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, ProjectOnly, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Valid kinds of context items attached to a workspace.</summary>
public static class WorkspaceContextKinds
{
    public const string RepoPath = "repo_path";
    public const string Note = "note";
    public const string File = "file";

    public static bool IsValid(string? value) =>
        string.Equals(value, RepoPath, StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, Note, StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, File, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Valid instructions refresh modes for a workspace.</summary>
public static class WorkspaceInstructionsModes
{
    public const string Manual = "manual";
    public const string Suggest = "suggest";
    public const string Auto = "auto";

    public static bool IsValid(string? value) =>
        string.Equals(value, Manual, StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, Suggest, StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, Auto, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A ready-made prompt offered on the empty screen of a project session.</summary>
public sealed record WorkspaceStarterPrompt(string Title, string Prompt)
{
    public const int MaxCount = 12;
    public const int MaxTitleLength = 60;
    public const int MaxPromptLength = 4000;

    /// <summary>Returns why the list is not acceptable, or null when it is (a null list is fine).</summary>
    public static string? Validate(IReadOnlyList<WorkspaceStarterPrompt>? prompts)
    {
        if (prompts is null)
            return null;
        if (prompts.Count > MaxCount)
            return $"São permitidas até {MaxCount} frases prontas.";
        foreach (var item in prompts)
        {
            if (string.IsNullOrWhiteSpace(item?.Title) || string.IsNullOrWhiteSpace(item.Prompt))
                return "Cada frase pronta precisa de título e texto.";
            if (item.Title.Trim().Length > MaxTitleLength)
                return $"O título de uma frase pronta pode ter até {MaxTitleLength} caracteres.";
            if (item.Prompt.Trim().Length > MaxPromptLength)
                return $"O texto de uma frase pronta pode ter até {MaxPromptLength} caracteres.";
        }
        return null;
    }
}

/// <summary>
/// A workspace (Project) is a persistent container of shared context (instructions, repo files, notes,
/// memory policy, defaults) that groups multiple isolated sessions (threads).
/// </summary>
public sealed record Workspace(
    string Id,
    string Name,
    string? Description,
    string? Icon,
    string? Color,
    string? RepoPath,
    string? DefaultBaseRef,
    string? Instructions,
    string MemoryMode,
    string? DefaultWorker,
    string? DefaultModel,
    string? TestCommand,
    string? BuildCommand,
    bool? AutoMerge,
    DateTimeOffset? ArchivedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string InstructionsMode = WorkspaceInstructionsModes.Manual,
    string? PendingInstructions = null,
    string? PendingInstructionsReason = null,
    DateTimeOffset? PendingInstructionsAt = null,
    string? PreviousInstructions = null,
    DateTimeOffset? InstructionsUpdatedAt = null,
    int JobsSinceInstructionsUpdate = 0,
    string DefaultMode = WorkspaceModes.Code,
    IReadOnlyList<string>? McpServers = null,
    IReadOnlyList<WorkspaceStarterPrompt>? StarterPrompts = null,
    WorkspacePause? Pause = null)
{
    /// <summary>A pause whose time came no longer counts, even before it is cleared.</summary>
    public bool IsPaused(DateTimeOffset now) => Pause is not null && (Pause.Until is not { } until || until > now);
}

/// <summary>A paused project starts no job and its automatic tasks call no model.</summary>
/// <param name="Until">When it goes on by itself; null waits for a person.</param>
public sealed record WorkspacePause(DateTimeOffset At, string? Reason = null, DateTimeOffset? Until = null);

/// <summary>Lightweight summary for list views, including active thread and context item counts.</summary>
public sealed record WorkspaceSummary(
    Workspace Workspace,
    int ActiveThreads,
    int ContextItemCount);

/// <summary>One piece of shared context attached to a workspace: either a repository path or a free-form note.</summary>
public sealed record WorkspaceContextItem(
    string Id,
    string WorkspaceId,
    string Kind,
    string Label,
    string Value,
    bool Pinned,
    int SortOrder,
    DateTimeOffset CreatedAt);

/// <summary>Full workspace detail including all context items.</summary>
public sealed record WorkspaceDetail(
    Workspace Workspace,
    IReadOnlyList<WorkspaceContextItem> ContextItems);

/// <summary>Budget accounting for one context item in a built project context block.</summary>
public sealed record WorkspaceContextItemBudget(
    string ItemId,
    string Label,
    string Kind,
    bool Pinned,
    int IncludedChars,
    int OriginalChars,
    bool Truncated,
    bool Overflow,
    bool Missing);

/// <summary>Result of building a workspace context block, with the character budget report.</summary>
public sealed record WorkspaceContextBuildResult(
    string? Text,
    int TotalChars,
    int BudgetChars,
    int InstructionsChars,
    bool InstructionsTruncated,
    IReadOnlyList<WorkspaceContextItemBudget> Items);

/// <summary>Patch input for updating a workspace context item; null fields are left unchanged.</summary>
public sealed record WorkspaceContextItemPatch(
    string? Label = null,
    string? Value = null,
    bool? Pinned = null,
    int? SortOrder = null);

/// <summary>Input for creating or updating a workspace. All fields optional except Name.</summary>
public sealed record WorkspaceUpsert(
    string Name,
    string? Description = null,
    string? Icon = null,
    string? Color = null,
    string? RepoPath = null,
    string? DefaultBaseRef = null,
    string? Instructions = null,
    string? MemoryMode = null,
    string? DefaultWorker = null,
    string? DefaultModel = null,
    string? TestCommand = null,
    string? BuildCommand = null,
    bool? AutoMerge = null,
    bool? Archived = null,
    string? InstructionsMode = null,
    string? DefaultMode = null,
    IReadOnlyList<string>? McpServers = null,
    IReadOnlyList<WorkspaceStarterPrompt>? StarterPrompts = null);

/// <summary>Input for adding a context item to a workspace.</summary>
public sealed record WorkspaceContextItemCreate(
    string Kind,
    string Label,
    string Value,
    bool Pinned = false,
    int? SortOrder = null);

/// <summary>Metadata attached to a thread (root job) enabling pinning, archiving, workspace moves, and split tracking.</summary>
public sealed record ThreadMetadata(
    string RootJobId,
    string? WorkspaceId,
    string? Title,
    bool Pinned,
    bool Archived,
    string? MovedFromWorkspaceId,
    string? SummaryCheckpoint,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>Patch input for updating thread metadata.</summary>
public sealed record ThreadMetadataPatch(
    string? WorkspaceId = null,
    bool ClearWorkspace = false,
    string? Title = null,
    bool ClearTitle = false,
    bool? Pinned = null,
    bool? Archived = null,
    string? SummaryCheckpoint = null);

/// <summary>Result of an instructions refresh operation.</summary>
public sealed record InstructionsRefreshResult(
    bool Updated,
    bool Applied,
    string? Instructions,
    string? Reason,
    string? Provider,
    WorkspaceDetail Workspace);

/// <summary>Seed returned when splitting a thread to start a new one in a project with context summary.</summary>
public sealed record ThreadSplitSeed(
    string SourceRootJobId,
    string? WorkspaceId,
    string? RepoPath,
    string? SuggestedBaseRef,
    string SummaryCheckpoint,
    bool ContextCut);
