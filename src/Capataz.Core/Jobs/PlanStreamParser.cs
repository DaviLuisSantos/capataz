using System.Text;
using System.Text.Json;

namespace Capataz.Core.Jobs;

/// <summary>
/// Reads the plan while the Claude lead is still writing it. With <c>--include-partial-messages</c>, the structured output
/// arrives as the input of the <c>StructuredOutput</c> tool call, streamed as <c>input_json_delta</c> chunks of
/// <c>stream_event</c> lines. The parser scans that partial JSON and reports each subtask object of the root
/// <c>subtasks</c> array as soon as its closing brace arrives, together with the root <c>atomic</c> flag once its value has
/// been written and the number of subtask objects begun so far.
/// </summary>
/// <remarks>
/// Lines of any other kind (assistant messages, tool results, results, non-JSON) are ignored, as are events of a
/// sub-agent (<c>parent_tool_use_id</c> set). A second <c>StructuredOutput</c> call (the CLI asks again when the first one
/// does not match the schema) starts a new document: what it closes is reported again, and the caller decides.
/// </remarks>
public sealed class PlanStreamParser
{
    /// <summary>Name of the tool the CLI turns <c>--json-schema</c> into.</summary>
    public const string StructuredOutputTool = "StructuredOutput";

    /// <summary>How a line made by <see cref="DeltaLine"/> starts.</summary>
    internal const string DeltaLineStart = "{\"type\":\"plan_delta\"";

    private readonly StringBuilder _buffer = new();
    private readonly List<char> _stack = [];
    private int _activeBlock = -1;
    private int _scanned;
    private bool _inString;
    private bool _escape;
    private int _stringStart;
    private bool _expectKey;
    private string? _pendingKey;
    private string? _rootKey;
    private readonly StringBuilder _scalar = new();
    private int _elementStart = -1;

    /// <summary>The root <c>atomic</c> flag once written; null while unknown.</summary>
    public bool? Atomic { get; private set; }

    /// <summary>Subtask objects begun in the current document (closed or not).</summary>
    public int SubtasksStarted { get; private set; }

    /// <summary>Number of <c>StructuredOutput</c> calls seen; more than one means the lead answered again.</summary>
    public int Documents { get; private set; }

    /// <summary>
    /// Feeds one stdout line of the lead; returns the subtasks this line closed (usually none, at most a few). A subtask
    /// whose JSON cannot be read as a <see cref="Subtask"/> is left out.
    /// </summary>
    public IReadOnlyList<Subtask> Feed(string line)
    {
        if (line?.StartsWith(DeltaLineStart, StringComparison.Ordinal) == true)
            return FeedJson(DeltaText(line));
        if (string.IsNullOrWhiteSpace(line) || !line.Contains("\"stream_event\"", StringComparison.Ordinal))
            return [];
        string? chunk;
        try
        {
            using var doc = JsonDocument.Parse(line);
            chunk = Chunk(doc.RootElement);
        }
        catch (JsonException)
        {
            return [];
        }
        if (string.IsNullOrEmpty(chunk))
            return [];
        _buffer.Append(chunk);
        return Scan();
    }

    /// <summary>
    /// A piece of a plan streamed as plain text, as a line for <see cref="LeadRequest.OnLine"/>, which <see cref="Feed"/>
    /// passes to <see cref="FeedJson"/>.
    /// </summary>
    public static string DeltaLine(string fragment) => JsonSerializer.Serialize(new { type = "plan_delta", text = fragment });

    private static string DeltaText(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                ? text.GetString()!
                : "";
        }
        catch (JsonException)
        {
            return "";
        }
    }

    /// <summary>
    /// Like <see cref="Feed"/> for a lead that streams the plan as plain text (the REST leads): the next piece of the JSON
    /// itself. One parser reads one answer.
    /// </summary>
    public IReadOnlyList<Subtask> FeedJson(string fragment)
    {
        if (string.IsNullOrEmpty(fragment))
            return [];
        if (Documents == 0)
            Documents = 1;
        _buffer.Append(fragment);
        return Scan();
    }

    /// <summary>The partial JSON of the current <c>StructuredOutput</c> call, or null when this line adds none.</summary>
    private string? Chunk(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("type", out var type) || type.GetString() != "stream_event"
            || (root.TryGetProperty("parent_tool_use_id", out var parent) && parent.ValueKind == JsonValueKind.String)
            || !root.TryGetProperty("event", out var ev) || ev.ValueKind != JsonValueKind.Object
            || !ev.TryGetProperty("type", out var evType))
            return null;

        switch (evType.GetString())
        {
            case "message_start":
                _activeBlock = -1;
                return null;
            case "content_block_start":
                if (ev.TryGetProperty("content_block", out var block) && block.ValueKind == JsonValueKind.Object
                    && block.TryGetProperty("type", out var bt) && bt.GetString() == "tool_use"
                    && block.TryGetProperty("name", out var name) && name.GetString() == StructuredOutputTool
                    && ev.TryGetProperty("index", out var index) && index.TryGetInt32(out var i))
                {
                    _activeBlock = i;
                    Reset();
                    Documents++;
                }
                return null;
            case "content_block_delta":
                if (_activeBlock < 0
                    || !ev.TryGetProperty("index", out var di) || !di.TryGetInt32(out var d) || d != _activeBlock
                    || !ev.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object
                    || !delta.TryGetProperty("type", out var dt) || dt.GetString() != "input_json_delta"
                    || !delta.TryGetProperty("partial_json", out var pj) || pj.ValueKind != JsonValueKind.String)
                    return null;
                return pj.GetString();
            case "content_block_stop":
                if (ev.TryGetProperty("index", out var si) && si.TryGetInt32(out var s) && s == _activeBlock)
                    _activeBlock = -1;
                return null;
            default:
                return null;
        }
    }

    private void Reset()
    {
        _buffer.Clear();
        _stack.Clear();
        _scanned = 0;
        _inString = _escape = _expectKey = false;
        _pendingKey = _rootKey = null;
        _scalar.Clear();
        _elementStart = -1;
        Atomic = null;
        SubtasksStarted = 0;
    }

    private bool InSubtasks => _rootKey == "subtasks" && _stack.Count >= 2 && _stack[1] == '[';

    private List<Subtask> Scan()
    {
        var closed = new List<Subtask>();
        for (; _scanned < _buffer.Length; _scanned++)
        {
            var i = _scanned;
            var c = _buffer[i];
            if (_inString)
            {
                if (_escape) _escape = false;
                else if (c == '\\') _escape = true;
                else if (c == '"')
                {
                    _inString = false;
                    if (_stack.Count == 1 && _expectKey)
                        _pendingKey = ReadString(i);
                }
                continue;
            }

            switch (c)
            {
                case '"':
                    _inString = true;
                    _stringStart = i;
                    break;
                case '{':
                    _stack.Add('{');
                    if (_stack.Count == 1)
                        _expectKey = true;
                    else if (_stack.Count == 3 && InSubtasks)
                    {
                        _elementStart = i;
                        SubtasksStarted++;
                    }
                    break;
                case '[':
                    _stack.Add('[');
                    break;
                case '}':
                case ']':
                    if (_stack.Count == 1)
                        EndScalar();
                    if (c == '}' && _stack.Count == 3 && InSubtasks && _elementStart >= 0)
                    {
                        if (Read(_buffer.ToString(_elementStart, i - _elementStart + 1)) is { } subtask)
                            closed.Add(subtask);
                        _elementStart = -1;
                    }
                    if (_stack.Count > 0)
                        _stack.RemoveAt(_stack.Count - 1);
                    break;
                case ':':
                    if (_stack.Count == 1)
                    {
                        _rootKey = _pendingKey;
                        _pendingKey = null;
                        _expectKey = false;
                        _scalar.Clear();
                    }
                    break;
                case ',':
                    if (_stack.Count == 1)
                    {
                        EndScalar();
                        _expectKey = true;
                    }
                    break;
                default:
                    if (_stack.Count == 1 && _rootKey is not null && !char.IsWhiteSpace(c))
                    {
                        _scalar.Append(c);
                        EndScalarIfWhole();
                    }
                    break;
            }
        }
        return closed;
    }

    private void EndScalarIfWhole()
    {
        if (_rootKey != "atomic")
            return;
        var token = _scalar.ToString();
        if (token == "true") Atomic = true;
        else if (token == "false") Atomic = false;
    }

    private void EndScalar()
    {
        EndScalarIfWhole();
        _scalar.Clear();
    }

    private string? ReadString(int end)
    {
        try
        {
            return JsonSerializer.Deserialize<string>(_buffer.ToString(_stringStart, end - _stringStart + 1));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Subtask? Read(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Subtask>(json, CapatazJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The <c>stream_event</c> lines the Claude CLI would print while writing <paramref name="json"/> as structured output,
    /// in chunks of <paramref name="chunkSize"/> characters. For tests and the fake lead.
    /// </summary>
    public static IReadOnlyList<string> SyntheticLines(string json, int chunkSize = 40)
    {
        static string Line(object ev) => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "stream_event", ["event"] = ev, ["parent_tool_use_id"] = null,
        });

        var lines = new List<string>
        {
            Line(new { type = "message_start", message = new { id = "msg_synthetic", role = "assistant" } }),
            Line(new Dictionary<string, object>
            {
                ["type"] = "content_block_start", ["index"] = 0,
                ["content_block"] = new { type = "tool_use", id = "toolu_synthetic", name = StructuredOutputTool, input = new { } },
            }),
        };
        for (var i = 0; i < json.Length; i += Math.Max(1, chunkSize))
        {
            var part = json.Substring(i, Math.Min(Math.Max(1, chunkSize), json.Length - i));
            lines.Add(Line(new { type = "content_block_delta", index = 0, delta = new { type = "input_json_delta", partial_json = part } }));
        }
        lines.Add(Line(new { type = "content_block_stop", index = 0 }));
        lines.Add(Line(new { type = "message_stop" }));
        return lines;
    }
}
