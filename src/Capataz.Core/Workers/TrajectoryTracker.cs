using System.Text.Json;
using System.Text.RegularExpressions;

namespace Capataz.Core.Workers;

/// <summary>
/// Compact trajectory of one worker run, stored on <c>worker.finished</c> so outcomes can be correlated with how the run
/// went. Counts are in tool calls (the activities of the run), the one unit every worker reports.
/// </summary>
/// <param name="ToolCalls">Tool calls of the run.</param>
/// <param name="FileChanges">Tool calls that changed a file (edit, write, patch).</param>
/// <param name="FirstFileChangeAt">1-based index of the first file change; null when the run changed nothing.</param>
/// <param name="MaxCallsWithoutFileChange">Longest stretch of calls without a file change, the leading one included.</param>
/// <param name="CallsSinceFileChange">Calls since the last file change (or the start) when the run ended.</param>
/// <param name="MaxRepeatedCall">Most times one non-edit call (tool and target) was made, not necessarily in a row.</param>
/// <param name="ToolErrors">Tool calls that ended in error (failed command, rejected tool).</param>
/// <param name="MaxConsecutiveErrors">Longest run of errors in a row.</param>
/// <param name="MaxRepeatedError">Most times the same error line was seen.</param>
/// <param name="RevertCommands">Commands that undo changes (git checkout/restore/reset/stash).</param>
/// <param name="MaxSecondsWithoutFileChange">Longest wall-clock time without a file change; null when not measured live.</param>
/// <param name="Rule">The early-escalation rule that fired, or would have fired in shadow mode; null when none did.</param>
/// <param name="RuleAt">Tool call at which <paramref name="Rule"/> fired.</param>
/// <param name="Escalated">True when the rule fired with early escalation on, so the run was cancelled.</param>
public sealed record TrajectorySummary(
    int ToolCalls,
    int FileChanges,
    int? FirstFileChangeAt,
    int MaxCallsWithoutFileChange,
    int CallsSinceFileChange,
    int MaxRepeatedCall,
    int ToolErrors,
    int MaxConsecutiveErrors,
    int MaxRepeatedError,
    int RevertCommands,
    int? MaxSecondsWithoutFileChange = null,
    string? Rule = null,
    int? RuleAt = null,
    bool Escalated = false);

/// <summary>A notice to a run that is not progressing.</summary>
/// <param name="Rule">One of <see cref="NudgeRules"/>.</param>
/// <param name="Text">What the worker is told.</param>
public sealed record TrajectoryNudge(string Rule, string Text);

/// <summary>Why a worker was told to change course (recorded in <c>worker.nudged</c>).</summary>
public static class NudgeRules
{
    public const string NoFileChange = "no_file_change";
    public const string EditThrash = "edit_thrash";
    public const string Monologue = "monologue";
    /// <summary>The run ended without changing any file and without saying why.</summary>
    public const string NoChanges = "no_changes";
}

/// <summary>
/// Records the trajectory signals of one worker run from its activity stream and raw stdout lines, and applies the
/// early-escalation rule of <see cref="TrajectoryOptions"/>. With <c>EarlyEscalate</c> off the rule still runs in shadow
/// mode: what it would have done goes into the summary, but <see cref="FeedActivity"/> never asks for a cancel.
/// Thread-safe: worker callbacks may arrive from more than one thread.
/// </summary>
public sealed partial class TrajectoryTracker
{
    /// <summary>Prefix of the rule reasons, after <see cref="WorkerFailures.Stuck"/> in a failure reason.</summary>
    public const string ReasonPrefix = "no progress";

    private static readonly HashSet<string> EditTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "edit", "write", "patch", "multiedit", "notebookedit", "file_change", "edit_file", "write_file", "create_file",
        "apply_patch", "str_replace_editor", "str_replace_based_edit_tool", "replace_file_content",
        "multi_replace_file_content", "write_to_file",
    };

    private readonly TrajectoryOptions _options;
    private readonly bool _readOnly;
    private readonly TimeProvider? _time;
    private readonly Lock _gate = new();

    private int _calls, _fileChanges, _lastChangeAt, _maxWithout, _maxRepeatedCall;
    private int? _firstChangeAt;
    private bool _lastCallFailed;
    private int _errors, _consecutiveErrors, _maxConsecutiveErrors, _maxRepeatedError, _reverts;
    private readonly Dictionary<(string Tool, string? Target), int> _callCounts = new();
    private readonly Dictionary<string, int> _errorCounts = new(StringComparer.Ordinal);
    private readonly DateTimeOffset _startedAt;
    private DateTimeOffset _lastChangeTime;
    private TimeSpan _maxIdle;
    private string? _rule;
    private int? _ruleAt;

    /// <summary>Messages in a row, with no tool call between them, that count as a monologue.</summary>
    private const int MonologueMessages = 3;

    private readonly Action<TrajectoryNudge>? _onNudge;
    private readonly HashSet<string> _nudged = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Edits, string? Error, int ErrorsSeen)> _edits = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastError;
    private int _messages;

    /// <param name="readOnly">A read-only run never changes files, so the file-change rule does not apply to it.</param>
    /// <param name="time">Clock for the time without a file change; null for a replay, which has no timing.</param>
    /// <param name="onNudge">Gets each notice, once per rule and limit, before the rule that cancels the run. Must not block.</param>
    public TrajectoryTracker(
        TrajectoryOptions? options = null, bool readOnly = false, TimeProvider? time = null, Action<TrajectoryNudge>? onNudge = null)
    {
        _onNudge = readOnly ? null : onNudge;
        _options = options ?? new TrajectoryOptions();
        _readOnly = readOnly;
        _time = time;
        _startedAt = _lastChangeTime = time?.GetUtcNow() ?? default;
    }

    /// <summary>The rule reason when it fired with early escalation on: the run must be cancelled.</summary>
    public string? TriggeredReason { get; private set; }

    /// <summary>Whether the tool of an activity changes files.</summary>
    public static bool IsFileChange(string tool) => EditTools.Contains(tool.Trim());

    /// <summary>Whether an activity (by tool name or ACP kind) changes files.</summary>
    public static bool IsFileChange(WorkerActivity activity) =>
        IsFileChange(activity.Tool)
        || (activity.Kind is { Length: > 0 } k && (
            string.Equals(k, "edit", StringComparison.OrdinalIgnoreCase)
            || string.Equals(k, "delete", StringComparison.OrdinalIgnoreCase)
            || string.Equals(k, "move", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Records one tool call; returns the rule reason when early escalation is on and the rule fires.</summary>
    public string? FeedActivity(WorkerActivity activity)
    {
        var tool = activity.Tool.Trim();
        if (tool.Length == 0)
            return null;
        var target = string.IsNullOrWhiteSpace(activity.Target) ? null : activity.Target.Trim();
        lock (_gate)
        {
            // A call whose result was not an error ends the run of consecutive errors.
            if (!_lastCallFailed)
                _consecutiveErrors = 0;
            _lastCallFailed = false;
            _calls++;
            _messages = 0;
            var fileChange = activity.Changed ?? IsFileChange(activity);
            if (fileChange)
            {
                _fileChanges++;
                _firstChangeAt ??= _calls;
                _lastChangeAt = _calls;
                if (_time is not null)
                {
                    var now = _time.GetUtcNow();
                    _maxIdle = Max(_maxIdle, now - _lastChangeTime);
                    _lastChangeTime = now;
                }
                if (target is not null)
                    WatchThrash(target);
            }
            else
            {
                var key = (tool.ToLowerInvariant(), target);
                var n = _callCounts[key] = _callCounts.GetValueOrDefault(key) + 1;
                _maxRepeatedCall = Math.Max(_maxRepeatedCall, n);
                if (target is not null && RevertCommand().IsMatch(target))
                    _reverts++;
            }
            _maxWithout = Math.Max(_maxWithout, _calls - _lastChangeAt);
            Evaluate(tool, target, fileChange);
            if (_rule is null)
                WatchIdleCalls();
            return TriggeredReason;
        }
    }

    private void WatchIdleCalls()
    {
        var idle = _calls - _lastChangeAt;
        if (_options.SecondNudgeCallsWithoutFileChange > 0 && idle >= _options.SecondNudgeCallsWithoutFileChange)
            Nudge(NudgeRules.NoFileChange, "second", $"{idle} tool calls without changing any file. Stop exploring: make the edit now with what you know, "
                + "or end with STATUS: no_change - <what blocks you>. The run is stopped if this goes on.");
        else if (_options.NudgeCallsWithoutFileChange > 0 && idle >= _options.NudgeCallsWithoutFileChange)
            Nudge(NudgeRules.NoFileChange, "first", $"{idle} tool calls without changing any file. If you know what to change, edit it now; "
                + "if something is missing, look only for that.");
    }

    /// <summary>Edits of the same file count only when the same error came back after each of them.</summary>
    private void WatchThrash(string file)
    {
        var seen = _edits.TryGetValue(file, out var last);
        var again = seen && _errors > last.ErrorsSeen && (last.Error is null || last.Error == _lastError);
        var edits = again ? last.Edits + 1 : 1;
        _edits[file] = (edits, again ? _lastError : null, _errors);
        if (_options.MaxEditThrashPerFile > 0 && edits >= _options.MaxEditThrashPerFile)
            Nudge(NudgeRules.EditThrash, "", $"'{Clip(file)}' was edited {edits} times and the same error came back: {Clip(_lastError!)}. "
                + "Change the approach: read the error again and look for the cause outside those lines.");
    }

    private void Nudge(string rule, string step, string text)
    {
        if (_onNudge is not null && _nudged.Add(rule + step))
            _onNudge(new TrajectoryNudge(rule, text));
    }

    /// <summary>Records one raw stdout line of the worker: a tool result that is an error counts as one.</summary>
    public void FeedLine(string? line)
    {
        if (ToolError(line) is not { } error)
        {
            if (_onNudge is not null && IsMessage(line))
                lock (_gate)
                {
                    // After an edit, several messages are the report of the work.
                    if (++_messages >= MonologueMessages && _fileChanges == 0)
                        Nudge(NudgeRules.Monologue, "", $"{_messages} messages in a row without using a tool or changing any file. "
                            + "Do not describe the change: make it.");
                }
            return;
        }
        lock (_gate)
        {
            _errors++;
            _lastError = error;
            if (!_lastCallFailed)
                _consecutiveErrors++;
            _lastCallFailed = true;
            _maxConsecutiveErrors = Math.Max(_maxConsecutiveErrors, _consecutiveErrors);
            var n = _errorCounts[error] = _errorCounts.GetValueOrDefault(error) + 1;
            _maxRepeatedError = Math.Max(_maxRepeatedError, n);
            if (_rule is null && _options.MaxRepeatedError > 0 && n >= _options.MaxRepeatedError)
                Fire($"{ReasonPrefix}: the same error {n} times: {Clip(error)}");
        }
    }

    private void Evaluate(string tool, string? target, bool isFileChange)
    {
        if (_rule is not null)
            return;
        if (!_readOnly && _options.MaxCallsWithoutFileChange > 0 && _calls - _lastChangeAt >= _options.MaxCallsWithoutFileChange)
        {
            Fire(_firstChangeAt is null
                ? $"{ReasonPrefix}: {_calls - _lastChangeAt} tool calls without changing any file"
                : $"{ReasonPrefix}: {_calls - _lastChangeAt} tool calls since the last file change");
            return;
        }
        if (_options.MaxRepeatedCall > 0 && !isFileChange
            && _callCounts.GetValueOrDefault((tool.ToLowerInvariant(), target)) >= _options.MaxRepeatedCall)
            Fire($"{ReasonPrefix}: '{tool}'{(target is null ? "" : $" on '{Clip(target)}'")} called {_options.MaxRepeatedCall} times");
    }

    private void Fire(string reason)
    {
        _rule = reason;
        _ruleAt = _calls;
        if (_options.EarlyEscalate)
            TriggeredReason = reason;
    }

    /// <summary>The trajectory so far.</summary>
    public TrajectorySummary Summary()
    {
        lock (_gate)
        {
            int? idle = null;
            if (_time is not null)
                idle = (int)Max(_maxIdle, _time.GetUtcNow() - _lastChangeTime).TotalSeconds;
            return new TrajectorySummary(
                _calls, _fileChanges, _firstChangeAt, _maxWithout, _calls - _lastChangeAt, _maxRepeatedCall,
                _errors, _maxConsecutiveErrors, _maxRepeatedError, _reverts, idle, _rule, _ruleAt,
                Escalated: TriggeredReason is not null);
        }
    }

    /// <summary>
    /// The error of a tool result line, normalized to its first line; null when the line is not a failed tool result.
    /// Knows dsh (<c>tool_result</c> not completed), Codex exec and app-server (failed command), Antigravity (tool step in
    /// error, or a command with a non-zero exit) and Claude (<c>tool_result</c> with <c>is_error</c>).
    /// </summary>
    public static string? ToolError(string? line)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{'))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            switch (Str(root, "type"))
            {
                case "tool_call_update" when Str(root, "status") == "failed":
                    return Normalize(Str(root, "error") ?? "tool error");
                case "tool_result":
                    return Str(root, "status") is { } status && status != "completed"
                        ? Normalize(Str(root, "result") ?? status) : null;
                case "tool_use" when root.TryGetProperty("part", out var part) && part.ValueKind == JsonValueKind.Object
                    && part.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.Object
                    && Str(state, "status") == "error":
                    return Normalize(Str(state, "error") ?? Str(state, "output") ?? "tool error");
                case "item.completed" when root.TryGetProperty("item", out var item):
                    return FailedCommand(item, "command_execution", "exit_code", "aggregated_output");
                case "user":
                    return ClaudeError(root);
            }
            if (Str(root, "method") == "item/completed" && root.TryGetProperty("params", out var p)
                && p.ValueKind == JsonValueKind.Object && p.TryGetProperty("item", out var appItem))
                return FailedCommand(appItem, "commandExecution", "exitCode", "aggregatedOutput");
            if (Str(root, "event") == "step_update" && root.TryGetProperty("step_update", out var u) && u.ValueKind == JsonValueKind.Object
                && Str(u, "step_type") == "tool")
            {
                u.TryGetProperty("tool_info", out var info);
                if (Str(u, "state") == "ERROR")
                    return Normalize(info.ValueKind == JsonValueKind.Object && info.TryGetProperty("error", out var err)
                        ? Str(err, "message") ?? "tool error" : "tool error");
                if (Str(u, "state") == "DONE" && Str(info, "output") is { } output
                    && ExitCode().Match(output) is { Success: true } m && m.Groups[1].Value != "0")
                    return Normalize(LastLine(output) ?? $"exit code {m.Groups[1].Value}");
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the line is one whole text message of the agent, with no tool call in it: Claude, Codex (exec and app-server) and
    /// OpenCode. The pieces of a streamed message do not count, nor does one that already ends the work with its status.
    /// </summary>
    internal static bool IsMessage(string? line)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{') || line.Contains("STATUS:", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            if (Str(root, "type") == "text")
                return root.TryGetProperty("part", out var part) && HasText(part);
            if (Str(root, "type") == "item.completed")
                return root.TryGetProperty("item", out var item) && Str(item, "type") == "agent_message" && HasText(item);
            if (Str(root, "method") == "item/completed")
                return root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
                    && p.TryGetProperty("item", out var appItem) && Str(appItem, "type") == "agentMessage" && HasText(appItem);
            if (Str(root, "type") != "assistant" || !root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
                || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                return false;
            var blocks = content.EnumerateArray().ToList();
            return blocks.Any(b => Str(b, "type") == "text" && HasText(b)) && blocks.All(b => Str(b, "type") is "text" or "thinking");
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasText(JsonElement element) => !string.IsNullOrWhiteSpace(Str(element, "text"));

    private static string? FailedCommand(JsonElement item, string type, string exitName, string outputName)
    {
        if (item.ValueKind != JsonValueKind.Object || Str(item, "type") != type)
            return null;
        var failed = Str(item, "status") == "failed"
            || (item.TryGetProperty(exitName, out var code) && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var c) && c != 0);
        if (!failed)
            return null;
        return Normalize(LastLine(Str(item, outputName)) ?? "command failed");
    }

    private static string? ClaudeError(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var block in content.EnumerateArray())
        {
            if (Str(block, "type") != "tool_result"
                || !block.TryGetProperty("is_error", out var isError) || isError.ValueKind != JsonValueKind.True)
                continue;
            if (block.TryGetProperty("content", out var text))
            {
                if (text.ValueKind == JsonValueKind.String)
                    return Normalize(text.GetString());
                if (text.ValueKind == JsonValueKind.Array)
                    foreach (var part in text.EnumerateArray())
                        if (Str(part, "text") is { } t)
                            return Normalize(t);
            }
            return "tool error";
        }
        return null;
    }

    /// <summary>The first non-empty line, collapsed and capped, so the same failure counts as the same error.</summary>
    private static string Normalize(string? text)
    {
        var line = text?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        if (line is null)
            return "error";
        line = MultiSpace().Replace(line, " ");
        return line.Length <= 160 ? line : line[..160];
    }

    private static string? LastLine(string? text) =>
        text?.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);

    private static string Clip(string text) => text.Length <= 80 ? text : text[..80] + "...";

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static string? Str(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    [GeneratedRegex(@"Command exited with code (-?\d+)")]
    private static partial Regex ExitCode();

    [GeneratedRegex(@"\bgit\s+(checkout\s+--|checkout\s+\S+\s+--|restore\b|reset\s+--hard|stash\b)", RegexOptions.IgnoreCase)]
    private static partial Regex RevertCommand();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpace();
}
