using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Capataz.Core.Workers;

/// <summary>The file tools of <see cref="FreeHttpWorker"/>, all inside the worktree and none that starts a process.</summary>
internal static class FreeHttpTools
{
    public const string CheckCompile = "check_compile";
    private const int MaxReadChars = 24_000;
    private const int MaxMatches = 80;
    private const int MaxLineChars = 240;
    private const int MaxAnchoredLines = 200;
    private const long MaxSearchedBytes = 1_000_000;

    public static JsonArray Declarations(bool readOnly, bool anchored, bool compiles)
    {
        var tools = new JsonArray
        {
            Tool("read_file", anchored
                    ? "Read a text file. Each line comes as 42:a3| code, where 42:a3 is the anchor of the line that edit_file asks for."
                    : "Read a text file, with line numbers.",
                """{"path":{"type":"string"},"start_line":{"type":"integer"},"end_line":{"type":"integer"}}""", "path"),
            Tool("list_files", "List the files of a folder and of those inside it.",
                """{"path":{"type":"string","description":"Relative folder; empty for the root."},"pattern":{"type":"string","description":"Such as *.cs"}}"""),
            Tool("grep", "Search the files with a regular expression. Returns path:line: text.",
                """{"pattern":{"type":"string"},"path":{"type":"string","description":"Relative folder or file; empty for everything."},"glob":{"type":"string","description":"Such as *.cs"}}""",
                "pattern"),
        };
        if (readOnly)
            return tools;
        tools.Add(anchored
            ? Tool("edit_file", "Change a file in one of two ways. With start and end, the anchors read_file showed: replaces those lines, both included, "
                    + "with new_text. With old_text, for a file you saw without anchors: replaces that text, which must be in the file exactly once, "
                    + "so there is no need to read the file first. To insert, repeat the line and add the new ones; to delete, send an empty new_text.",
                """{"path":{"type":"string"},"start":{"type":"string","description":"Anchor of the first line, such as 42:a3"},"end":{"type":"string","description":"Anchor of the last line"},"old_text":{"type":"string","description":"Instead of start and end: the exact text to replace, without line numbers"},"new_text":{"type":"string","description":"The new lines, without anchors"}}""",
                "path", "new_text")
            : Tool("edit_file", "Replace old_text, which must be in the file exactly once, with new_text.",
                """{"path":{"type":"string"},"old_text":{"type":"string"},"new_text":{"type":"string"}}""", "path", "old_text", "new_text"));
        tools.Add(Tool("write_file", "Create a file, or replace all of its content.",
            """{"path":{"type":"string"},"content":{"type":"string"}}""", "path", "content"));
        if (compiles)
            tools.Add(Tool(CheckCompile, "Compile what you changed so far and see the errors.", "{}"));
        return tools;
    }

    /// <summary>
    /// Runs a tool; <c>Wrote</c> when a file changed. An error is text for the model, never an exception.
    /// <paramref name="changed"/> are the files this run wrote: the line numbers the model saw of them may be old.
    /// </summary>
    public static (string Result, bool Wrote) Run(
        string root, string name, JsonElement args, bool readOnly, bool anchored, HashSet<string> changed, CancellationToken ct)
    {
        try
        {
            return name switch
            {
                "read_file" => (Read(root, args, anchored), false),
                "list_files" => (GeminiWorker.ListFilesTool(root, args), false),
                "grep" => (Grep(root, args, ct), false),
                "edit_file" or "write_file" when readOnly => ("Tool error: this task is read-only; files cannot be changed.", false),
                "edit_file" => Edit(root, args, changed),
                "write_file" => Write(root, args, changed),
                _ => ($"Unknown tool '{name}'.", false),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ($"Tool error: {ex.Message}", false);
        }
    }

    private static string Read(string root, JsonElement args, bool anchored)
    {
        var path = GeminiWorker.ResolveInside(root, Required(args, "path"));
        if (!File.Exists(path))
            return $"File not found: {Str(args, "path")}";
        var lines = AnchoredFileEditor.Split(File.ReadAllText(path));
        if (lines.Count == 0)
            return "The file is empty.";
        var start = Math.Clamp(Int(args, "start_line") ?? 1, 1, lines.Count);
        var end = Math.Clamp(Int(args, "end_line") ?? lines.Count, start, lines.Count);
        var sb = new StringBuilder();
        for (var i = start; i <= end; i++)
        {
            sb.Append(anchored ? AnchoredFileEditor.Format(lines, i, i) : $"{i}: {lines[i - 1]}\n");
            if (sb.Length >= MaxReadChars && i < end)
                return sb.Append($"... (cut at line {i} of {lines.Count}; read on with start_line)").ToString();
        }
        return sb.ToString();
    }

    private static (string, bool) Edit(string root, JsonElement args, HashSet<string> changed)
    {
        var path = Writable(root, Required(args, "path"));
        if (!File.Exists(path))
            return ($"File not found: {Str(args, "path")}", false);
        var content = Text(path);
        var newText = Str(args, "new_text") ?? throw new ArgumentException("new_text is required.");
        // By the arguments, not by the profile: the model may have changed in the middle of the conversation.
        if (Str(args, "old_text") is { Length: > 0 } oldText)
        {
            var newLine = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var wanted = oldText.ReplaceLineEndings(newLine);
            var at = content.IndexOf(wanted, StringComparison.Ordinal);
            if (at < 0)
                return ("Tool error: old_text is not in the file. Read it again and copy the text exactly.", false);
            if (content.IndexOf(wanted, at + 1, StringComparison.Ordinal) >= 0)
                return ("Tool error: old_text is in the file more than once. Give more of the lines around it.", false);
            return Save(root, path, changed, content, string.Concat(content.AsSpan(0, at), newText.ReplaceLineEndings(newLine), content.AsSpan(at + wanted.Length)));
        }
        // A small model often sends only the number, also of lines it saw with anchors. It is right while the file is as it was shown.
        var known = changed.Contains(path) ? [] : AnchoredFileEditor.Split(content);
        if (AnchorOf(args, "start", known) is not { } start || AnchorOf(args, "end", known) is not { } end)
            return (WithoutAnchors(content, args), false);
        var (ok, result) = AnchoredFileEditor.ApplyAnchoredEdit(content, start.Line, start.Hash, end.Line, end.Hash, newText);
        if (!ok)
            return ($"Tool error: {result}", false);
        var (saved, wrote) = Save(root, path, changed, content, result);
        return (wrote ? $"{saved} The lines now, with their new anchors:\n{AnchoredFileEditor.Around(result, start.Line, newText)}" : saved, wrote);
    }

    /// <summary>The anchor of an argument, or of its bare line number when it is one of the <paramref name="known"/> lines.</summary>
    private static (int Line, string Hash)? AnchorOf(JsonElement args, string name, List<string> known) =>
        AnchoredFileEditor.ParseAnchor(Str(args, name)) is { } anchor ? anchor
        : BareLine(args, name) is { } line && line >= 1 && line <= known.Count ? (line, AnchoredFileEditor.HashOf(known[line - 1])) : null;

    /// <summary>A line number alone, or with its code as in <c>42| code</c>; not one with a wrong hash.</summary>
    private static int? BareLine(JsonElement args, string name) =>
        Int(args, name) ?? (int.TryParse(Str(args, name)?.Split('|')[0], out var line) ? line : null);

    /// <summary>The answer to an edit whose line numbers may be old: the lines with the anchors, to save a read.</summary>
    private static string WithoutAnchors(string content, JsonElement args)
    {
        const string error = "Tool error: give start and end as anchors, such as 42:a3, or old_text with the exact text to replace. Nothing changed.";
        if ((LineOf(args, "start") ?? LineOf(args, "end")) is not { } start)
            return error;
        var end = Math.Clamp(LineOf(args, "end") ?? start, start, start + MaxAnchoredLines);
        var lines = AnchoredFileEditor.Format(AnchoredFileEditor.Split(content), start - 2, end + 2);
        return lines.Length == 0 ? error : $"{error} These are the lines now, with their anchors:\n{lines}";
    }

    /// <summary>The line number of an argument that may lack the hash.</summary>
    private static int? LineOf(JsonElement args, string name) =>
        Int(args, name) ?? (int.TryParse(Str(args, name)?.Split(':', '|')[0], out var line) ? line : null);

    private static (string, bool) Write(string root, JsonElement args, HashSet<string> changed)
    {
        var path = Writable(root, Required(args, "path"));
        var content = Str(args, "content") ?? throw new ArgumentException("content is required.");
        var before = File.Exists(path) ? Text(path) : null;
        if (before?.Contains("\r\n", StringComparison.Ordinal) == true)
            content = content.ReplaceLineEndings("\r\n");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return Save(root, path, changed, before, content);
    }

    /// <summary>The text of a file that will be written again: in another encoding, every accent of it would be lost.</summary>
    internal static string Text(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var start = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes, start, bytes.Length - start);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidOperationException("the file is not UTF-8, and editing it here would damage it. Leave it as it is and say so at the end.");
        }
    }

    /// <summary>UTF-8 with the byte order mark the file has now; without it for a new file.</summary>
    internal static UTF8Encoding EncodingOf(string path)
    {
        if (!File.Exists(path))
            return new UTF8Encoding(false);
        using var file = File.OpenRead(path);
        return new UTF8Encoding(file.ReadByte() == 0xEF && file.ReadByte() == 0xBB && file.ReadByte() == 0xBF);
    }

    /// <summary>Writes the text with the byte order mark the file had; a new file gets none.</summary>
    private static (string, bool) Save(string root, string path, HashSet<string> changed, string? before, string after)
    {
        var name = Path.GetRelativePath(root, path);
        if (before == after)
            return ($"Tool error: {name} already has exactly this text; nothing changed.", false);
        File.WriteAllText(path, after, EncodingOf(path));
        changed.Add(path);
        return ($"{(before is null ? "Created" : "Changed")} {name}.", true);
    }

    private static string Grep(string root, JsonElement args, CancellationToken ct)
    {
        var expression = new Regex(Required(args, "pattern"), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        var from = GeminiWorker.ResolveInside(root, Str(args, "path"));
        if (!File.Exists(from) && !Directory.Exists(from))
            return $"File not found: {Str(args, "path")}";
        var files = File.Exists(from) ? [from]
            : Directory.EnumerateFiles(from, Str(args, "glob") is { Length: > 0 } glob ? glob : "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                // A link may lead out of the worktree, or back into it.
                AttributesToSkip = FileAttributes.ReparsePoint,
            });
        var found = new StringBuilder();
        var matches = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetRelativePath(root, file);
            if (GeminiWorker.IsIgnoredPath(name) || new FileInfo(file).Length > MaxSearchedBytes)
                continue;
            var text = File.ReadAllText(file);
            if (text.Contains('\0'))
                continue;
            var lines = AnchoredFileEditor.Split(text);
            for (var i = 0; i < lines.Count; i++)
            {
                if (!expression.IsMatch(lines[i]))
                    continue;
                if (++matches > MaxMatches)
                    return found.Append($"... (more than {MaxMatches} matches; narrow the search)").ToString();
                var line = lines[i].Trim();
                found.Append(name.Replace('\\', '/')).Append(':').Append(i + 1).Append(": ")
                    .Append(line.Length <= MaxLineChars ? line : line[..MaxLineChars] + "...").Append('\n');
            }
        }
        return found.Length == 0 ? "No matches." : found.ToString();
    }

    /// <summary>Inside the worktree and not in the metadata of git, where a hook would run outside of it.</summary>
    private static string Writable(string root, string path)
    {
        var full = GeminiWorker.ResolveInside(root, path);
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("path must name a file.");
        // Windows drops the dots and spaces at the end of a name: ".git." is ".git".
        if (Path.GetRelativePath(root, full).Split('/', '\\').Any(s => s.TrimEnd('.', ' ').Split(':')[0].Equals(".git", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("the files of git cannot be changed.");
        for (var at = full; at is not null && at.Length > root.Length; at = Path.GetDirectoryName(at))
            if ((File.Exists(at) || Directory.Exists(at)) && File.GetAttributes(at).HasFlag(FileAttributes.ReparsePoint))
                throw new ArgumentException("a link cannot be changed.");
        return full;
    }

    private static JsonObject Tool(string name, string description, string properties, params string[] required) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = JsonNode.Parse(properties),
                ["required"] = new JsonArray([.. required.Select(r => (JsonNode)r)]),
            },
        },
    };

    private static string Required(JsonElement args, string name) =>
        Str(args, name) is { } value && !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException($"{name} is required.");

    private static string? Str(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // A small model often writes a number as text.
    private static int? Int(JsonElement args, string name) =>
        args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v) ? null
        : v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i
        : v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out i) ? i : null;
}
