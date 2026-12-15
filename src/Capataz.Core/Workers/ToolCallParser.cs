using System.Text.Json;
using System.Text.RegularExpressions;

namespace Capataz.Core.Workers;

/// <summary>
/// One start or end of a tool call, as read from one line of a worker's output. An end carries the tool and target of its
/// start (or of the line itself when the start was never seen), so it is a complete picture of the call.
/// </summary>
/// <param name="CallId">Id of the call within the run (the one of the worker, or a generated one).</param>
/// <param name="Ended">False for the start of a call, true for its end.</param>
/// <param name="Succeeded">Only on an end: whether the call worked; null when the line does not say.</param>
/// <param name="Error">One line of at most 160 characters, secrets masked.</param>
public sealed record ToolCallSignal(
    string CallId, bool Ended, ToolCallKind Kind, string Tool, string? Target,
    string? Scope, string? Description, bool? Succeeded = null, int? ExitCode = null, string? Error = null);

/// <summary>
/// Turns the lines of one worker run into <see cref="ToolCallSignal"/>s: the start and the end of each tool call, in the
/// formats of dsh, Claude, Codex (exec and app-server), Antigravity and OpenCode, and in the synthetic lines of ACP and
/// Gemini (<c>tool_call</c> / <c>tool_call_update</c>). One instance per run; not thread-safe. Never throws: a line it does
/// not understand gives no signal.
/// </summary>
public sealed partial class ToolCallParser
{
    private const int MaxTargetLength = 200;
    private const int MaxErrorLength = 160;

    private sealed record Open(ToolCallKind Kind, string Tool, string? Target, string? Scope, string? Description);

    private readonly Dictionary<string, Open> _open = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private int _generated;

    /// <summary>Feeds one stdout line; the signals it carries (none for anything that is not a tool call).</summary>
    public IReadOnlyList<ToolCallSignal> Feed(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.AsSpan().TrimStart().StartsWith("{"))
            return [];
        var signals = new List<ToolCallSignal>();
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
                Dispatch(root, line, signals);
        }
        catch (Exception)
        {
            // A line that cannot be read is not a tool call; the worker goes on.
        }
        return signals;
    }

    private void Dispatch(JsonElement root, string line, List<ToolCallSignal> signals)
    {
        switch (Str(root, "type"))
        {
            case "tool_call":
                DshStart(root, signals);
                return;
            case "tool_call_update":
                SyntheticEnd(root, signals);
                return;
            case "tool_result":
                DshEnd(root, line, signals);
                return;
            case "assistant":
                ClaudeStarts(root, signals);
                return;
            case "user":
                ClaudeEnds(root, signals);
                return;
            case "tool_use" when root.TryGetProperty("part", out var part) && part.ValueKind == JsonValueKind.Object:
                OpenCode(part, line, signals);
                return;
            case "item.started" when root.TryGetProperty("item", out var started):
                CodexItem(started, line, ended: false, signals);
                return;
            case "item.completed" when root.TryGetProperty("item", out var completed):
                CodexItem(completed, line, ended: true, signals);
                return;
        }

        if (Str(root, "event") == "step_update" && root.TryGetProperty("step_update", out var update))
        {
            Antigravity(update, line, signals);
            return;
        }
        var method = Str(root, "method");
        if (method is "item/started" or "item/completed"
            && root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
            && p.TryGetProperty("item", out var item))
            CodexItem(item, line, ended: method == "item/completed", signals);
    }

    // ---- dsh, ACP and Gemini: tool_call / tool_result / tool_call_update --------------------------------------------

    private void DshStart(JsonElement root, List<ToolCallSignal> signals)
    {
        if (Str(root, "tool") is not { Length: > 0 } tool || IsIgnored(tool))
            return;
        root.TryGetProperty("input", out var input);
        Start(Str(root, "callId"), ToolKinds.Of(tool, Str(root, "kind")), tool, input, signals);
    }

    private void DshEnd(JsonElement root, string line, List<ToolCallSignal> signals)
    {
        if (Str(root, "callId") is not { Length: > 0 } id)
            return;
        var succeeded = Str(root, "status") is null or "completed";
        var error = succeeded ? null : Mask(TrajectoryTracker.ToolError(line), MaxErrorLength) ?? "tool error";
        Full? end = null;
        if (Str(root, "tool") is { Length: > 0 } tool && !IsIgnored(tool))
        {
            root.TryGetProperty("input", out var input);
            end = Describe(ToolKinds.Of(tool, Str(root, "kind")), tool, input);
        }
        End(id, end, succeeded, null, error, signals);
    }

    private void SyntheticEnd(JsonElement root, List<ToolCallSignal> signals)
    {
        if (Str(root, "callId") is not { Length: > 0 } id)
            return;
        var status = Str(root, "status");
        if (status is not ("completed" or "failed"))
            return;
        var succeeded = status == "completed";
        var exit = Int(root, "exitCode");
        var error = succeeded ? null : Mask(Str(root, "error"), MaxErrorLength) ?? "tool error";
        End(id, null, succeeded, exit, error, signals);
    }

    // ---- Claude: every tool_use of an assistant message, every tool_result of a user message --------------------------

    private void ClaudeStarts(JsonElement root, List<ToolCallSignal> signals)
    {
        foreach (var block in ContentBlocks(root))
        {
            if (Str(block, "type") != "tool_use" || Str(block, "name") is not { Length: > 0 } name || IsIgnored(name))
                continue;
            block.TryGetProperty("input", out var input);
            Start(Str(block, "id"), ToolKinds.Of(name), name, input, signals);
        }
    }

    private void ClaudeEnds(JsonElement root, List<ToolCallSignal> signals)
    {
        foreach (var block in ContentBlocks(root))
        {
            if (Str(block, "type") != "tool_result" || Str(block, "tool_use_id") is not { Length: > 0 } id)
                continue;
            var failed = block.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True;
            End(id, null, !failed, null, failed ? Mask(ClaudeErrorText(block), MaxErrorLength) : null, signals);
        }
    }

    private static IEnumerable<JsonElement> ContentBlocks(JsonElement root)
    {
        if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
            && message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            return content.EnumerateArray();
        return [];
    }

    private static string ClaudeErrorText(JsonElement block)
    {
        if (block.TryGetProperty("content", out var text))
        {
            if (text.ValueKind == JsonValueKind.String)
                return text.GetString() ?? "";
            if (text.ValueKind == JsonValueKind.Array)
                foreach (var part in text.EnumerateArray())
                    if (Str(part, "text") is { } t)
                        return t;
        }
        return "tool error";
    }

    // ---- OpenCode: only the end is reported ---------------------------------------------------------------------------

    private void OpenCode(JsonElement part, string line, List<ToolCallSignal> signals)
    {
        if (Str(part, "tool") is not { Length: > 0 } tool || IsIgnored(tool))
            return;
        if (!part.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.Object)
            return;
        var status = Str(state, "status");
        if (status is not ("completed" or "error"))
            return;
        var id = Str(part, "callID") is { Length: > 0 } c ? c : NextId();
        if (!_seen.Add(id))
            return;
        state.TryGetProperty("input", out var input);
        var d = Describe(ToolKinds.Of(tool), tool, input);
        var ok = status == "completed";
        signals.Add(new ToolCallSignal(id, true, d.Kind, d.Tool, d.Target, d.Scope, d.Description, ok, null,
            ok ? null : Mask(TrajectoryTracker.ToolError(line), MaxErrorLength) ?? "tool error"));
    }

    // ---- Codex: exec (item.*) and app-server (item/*) ------------------------------------------------------------------

    private void CodexItem(JsonElement item, string line, bool ended, List<ToolCallSignal> signals)
    {
        if (item.ValueKind != JsonValueKind.Object)
            return;
        var d = CodexDescribe(item);
        if (d is null)
            return;
        var id = Str(item, "id");
        if (!ended)
        {
            StartDescribed(id, d, signals);
            return;
        }

        if (id is not { Length: > 0 })
            id = null;
        var exit = Int(item, "exit_code") ?? Int(item, "exitCode");
        var status = Str(item, "status");
        var failed = status is "failed" or "declined" || exit is { } code && code != 0;
        string? error = null;
        if (failed)
            error = Mask(TrajectoryTracker.ToolError(line), MaxErrorLength)
                ?? Mask(item.TryGetProperty("error", out var err) ? Str(err, "message") : null, MaxErrorLength)
                ?? "tool error";
        if (id is null)
        {
            // Nothing to pair it with: a completed item without an id is a whole call.
            signals.Add(new ToolCallSignal(NextId(), true, d.Kind, d.Tool, d.Target, d.Scope, d.Description, !failed, exit, error));
            return;
        }
        End(id, d, !failed, exit, error, signals);
    }

    private static Full? CodexDescribe(JsonElement item)
    {
        switch (Str(item, "type"))
        {
            case "command_execution" or "commandExecution":
                return new Full(ToolCallKind.Command, "command_execution", Clip(Mask(FirstLine(Str(item, "command")), MaxTargetLength), MaxTargetLength), null, null);
            case "file_change" or "fileChange":
                string? path = null;
                if (item.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array)
                    foreach (var change in changes.EnumerateArray())
                    {
                        path = Str(change, "path");
                        break;
                    }
                return new Full(ToolCallKind.Edit, "file_change", Clip(Mask(path, MaxTargetLength), MaxTargetLength), null, null);
            case "mcp_tool_call" or "mcpToolCall":
                var tool = Str(item, "tool") is { Length: > 0 } t ? t : "mcp_tool";
                return new Full(ToolKinds.Of(tool), tool, null, Clip(Mask(Str(item, "server"), MaxTargetLength), MaxTargetLength), null);
            case "web_search" or "webSearch":
                return new Full(ToolCallKind.Web, "web_search", Clip(Mask(FirstLine(Str(item, "query")), MaxTargetLength), MaxTargetLength), null, null);
            default:
                return null;
        }
    }

    // ---- Antigravity: step_update ACTIVE, then DONE or ERROR ----------------------------------------------------------

    private void Antigravity(JsonElement update, string line, List<ToolCallSignal> signals)
    {
        if (update.ValueKind != JsonValueKind.Object || Str(update, "step_type") != "tool"
            || Str(update, "tool_name") is not { Length: > 0 } tool || IsIgnored(tool))
            return;
        var state = Str(update, "state");
        if (state is not ("ACTIVE" or "DONE" or "ERROR"))
            return;
        JsonElement parameters = default;
        if (update.TryGetProperty("tool_info", out var info) && info.ValueKind == JsonValueKind.Object)
            info.TryGetProperty("parameters", out parameters);
        var hasIndex = update.TryGetProperty("step_index", out var si) && si.ValueKind == JsonValueKind.Number && si.TryGetInt32(out _);
        var id = hasIndex ? "step" + si.GetInt32() : null;
        var d = Describe(ToolKinds.Of(tool), tool, parameters);

        if (state == "ACTIVE")
        {
            // The same step is reported ACTIVE many times while it runs: only the first one is a start.
            StartDescribed(id, d, signals);
            return;
        }

        var exit = ExitCodeOf(info);
        var ok = state == "DONE" && exit is null or 0;
        string? error = null;
        if (!ok)
            error = Mask(TrajectoryTracker.ToolError(line), MaxErrorLength) ?? "tool error";
        if (id is null)
        {
            signals.Add(new ToolCallSignal(NextId(), true, d.Kind, d.Tool, d.Target, d.Scope, d.Description, ok, exit, error));
            return;
        }
        End(id, d, ok, exit, error, signals);
    }

    private static int? ExitCodeOf(JsonElement info)
    {
        if (Str(info, "output") is { } output && ExitCodeText().Match(output) is { Success: true } m
            && int.TryParse(m.Groups[1].Value, out var code))
            return code;
        return null;
    }

    // ---- shared ------------------------------------------------------------------------------------------------------

    private sealed record Full(ToolCallKind Kind, string Tool, string? Target, string? Scope, string? Description);

    private static bool IsIgnored(string tool) => string.Equals(tool.Trim(), "StructuredOutput", StringComparison.OrdinalIgnoreCase);

    private string NextId() => "auto-" + ++_generated;

    private void Start(string? callId, ToolCallKind kind, string tool, JsonElement input, List<ToolCallSignal> signals) =>
        StartDescribed(callId, Describe(kind, tool, input), signals);

    private void StartDescribed(string? callId, Full d, List<ToolCallSignal> signals)
    {
        var id = string.IsNullOrEmpty(callId) ? NextId() : callId;
        if (!_seen.Add(id))
            return;
        _open[id] = new Open(d.Kind, d.Tool, d.Target, d.Scope, d.Description);
        signals.Add(new ToolCallSignal(id, false, d.Kind, d.Tool, d.Target, d.Scope, d.Description));
    }

    /// <summary>
    /// Ends a call. A known start supplies the tool and target; otherwise the line's own <paramref name="fallback"/> does,
    /// and without one the end is ignored. An end of a call that already ended is ignored.
    /// </summary>
    private void End(string id, Full? fallback, bool succeeded, int? exitCode, string? error, List<ToolCallSignal> signals)
    {
        if (_open.Remove(id, out var open))
        {
            signals.Add(new ToolCallSignal(id, true, open.Kind, open.Tool, open.Target, open.Scope, open.Description, succeeded, exitCode, error));
            return;
        }
        if (fallback is null || !_seen.Add(id))
            return;
        signals.Add(new ToolCallSignal(id, true, fallback.Kind, fallback.Tool, fallback.Target, fallback.Scope, fallback.Description, succeeded, exitCode, error));
    }

    /// <summary>Target, scope and description of a call from its input; secrets masked, one line, capped.</summary>
    private static Full Describe(ToolCallKind kind, string tool, JsonElement input)
    {
        string? target = null, scope = null;
        var path = Str(input, "path") ?? Str(input, "Path");
        var pathIsTarget = false;
        foreach (var name in TargetFields)
        {
            if (Str(input, name) is not { Length: > 0 } value)
                continue;
            target = value;
            break;
        }
        if (target is null && path is not null)
        {
            target = path;
            pathIsTarget = true;
        }
        if (!pathIsTarget)
            scope = path;
        var description = Str(input, "description") ?? Str(input, "Description");
        return new Full(
            kind,
            tool,
            Clip(Mask(FirstLine(target), MaxTargetLength), MaxTargetLength),
            Clip(Mask(FirstLine(scope), MaxTargetLength), MaxTargetLength),
            Clip(Mask(FirstLine(description), MaxTargetLength), MaxTargetLength));
    }

    private static readonly string[] TargetFields =
    [
        "file_path", "filePath", "notebook_path", "pattern", "command", "CommandLine", "url", "Url", "query", "Query",
    ];

    private static string? Mask(string? text, int max) => Clip(SecretMask.Apply(FirstLine(text)), max);

    private static string? FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        return line is null ? null : Whitespace().Replace(line, " ");
    }

    private static string? Clip(string? text, int max)
    {
        if (text is null || text.Length <= max)
            return text;
        // Never cut a surrogate pair in half.
        var length = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return text[..length];
    }

    private static string? Str(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int? Int(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
            ? n
            : null;

    [GeneratedRegex(@"Command exited with code (-?\d+)")]
    private static partial Regex ExitCodeText();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
