namespace Capataz.Core.Workers;

/// <summary>What a tool call does, for the activity timeline. Serialized in camelCase (<c>read</c>, <c>command</c>...).</summary>
public enum ToolCallKind { Read, Search, Edit, Command, Web, Other }

/// <summary>Where a tool call came from: a worker of a subtask, a repair, the lead (planning) or a direct answer.</summary>
public enum ToolCallSource { Worker, Repair, Lead, Answer }

/// <summary>State of a tool call. <c>Unknown</c> means it ended without reporting a result.</summary>
public enum ToolCallState { Running, Ok, Error, Unknown }

/// <summary>
/// Payload of the transient <c>tool.call</c> event and one record of <c>logs/&lt;jobId&gt;.activity.jsonl</c>: the full
/// picture of one tool call at one moment. The reader keeps the record with the highest <paramref name="Seq"/> per
/// <paramref name="Id"/>.
/// </summary>
/// <param name="Id"><c>&lt;taskId&gt;:&lt;n&gt;:&lt;callId&gt;</c>; <c>n</c> is the number of the run within the process.</param>
/// <param name="Seq">Increasing per job, assigned by the recorder.</param>
/// <param name="SubtaskId"><c>lead</c>, <c>answer</c>, the id of the subtask, or null for the job itself.</param>
/// <param name="Tool">The original tool name.</param>
/// <param name="Target">What the call acts on; one line of at most 200 characters, secrets masked.</param>
/// <param name="Scope">A narrowing of the target (the directory of a search).</param>
/// <param name="Error">One line of at most 160 characters, secrets masked.</param>
public sealed record ToolCall(
    string Id,
    long Seq,
    string TaskId,
    string? SubtaskId,
    ToolCallSource Source,
    string? Worker,
    ToolCallKind Kind,
    string Tool,
    string? Target,
    string? Scope,
    string? Description,
    ToolCallState State,
    DateTimeOffset At,
    DateTimeOffset? EndedAt = null,
    long? DurationMs = null,
    int? ExitCode = null,
    string? Error = null);
