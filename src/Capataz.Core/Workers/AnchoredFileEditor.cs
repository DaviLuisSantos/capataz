using System.Text;
using System.Text.RegularExpressions;

namespace Capataz.Core.Workers;

/// <summary>
/// Edits by line number with a short hash of the line as proof that the model read it as it is now. A small model misses
/// the exact text of a long excerpt, but copies <c>42:a3</c> well.
/// </summary>
public static partial class AnchoredFileEditor
{
    /// <summary>Lines shown around a refused edit, and around one that was applied.</summary>
    private const int ContextLines = 4;

    /// <summary>Lines of an applied edit shown back; the rest was just written by the model.</summary>
    private const int MaxShownLines = 40;

    [GeneratedRegex(@"^\s*\d+:[0-9a-f]{2}\| ?", RegexOptions.CultureInvariant)]
    private static partial Regex Anchor();

    /// <summary>Every line as <c>42:a3| code</c>.</summary>
    public static string FormatWithAnchors(string content)
    {
        var lines = Split(content);
        return Format(lines, 1, lines.Count);
    }

    /// <summary>
    /// Replaces the lines from <paramref name="startLine"/> to <paramref name="endLine"/>, both included. An empty
    /// <paramref name="replacement"/> deletes them. Without a match of the hashes nothing changes, and the text returned says
    /// what the lines are now.
    /// </summary>
    public static (bool Ok, string UpdatedOrError) ApplyAnchoredEdit(
        string content, int startLine, string startHash, int endLine, string endHash, string replacement)
    {
        var lines = Split(content);
        if (startLine < 1 || endLine < startLine || endLine > Math.Max(1, lines.Count))
            return (false, $"Lines {startLine} to {endLine} are not a range of the file, which has {lines.Count} lines.");
        // An empty file has no line to anchor to: its line 1 is empty.
        if (lines.Count == 0)
            lines.Add("");
        if (!Matches(lines[startLine - 1], startHash) || !Matches(lines[endLine - 1], endHash))
        {
            return (false, "The file is not as you read it: the hash of the first or last line is another. Nothing changed. "
                + "These are the lines now; send the edit again with their anchors:\n"
                + Format(lines, startLine - ContextLines, endLine + ContextLines));
        }

        // The rest of the file keeps every break as it is, also in one that mixes them.
        var from = OffsetOf(content, startLine);
        var to = OffsetOf(content, endLine + 1);
        var newLine = content.Split("\r\n").Length * 2 > content.Split('\n').Length ? "\r\n" : "\n";
        var written = string.Join(newLine, WithoutAnchors(replacement));
        if (WithoutAnchors(replacement).Count > 0 && content.AsSpan(from, to - from).EndsWith("\n"))
            written += newLine;
        return (true, string.Concat(content.AsSpan(0, from), written, content.AsSpan(to)));
    }

    /// <summary>The lines written by an edit and those around them, with the anchors of the next edit.</summary>
    internal static string Around(string updated, int startLine, string replacement)
    {
        var lines = Split(updated);
        var written = Math.Min(WithoutAnchors(replacement).Count, MaxShownLines);
        return Format(lines, startLine - ContextLines, startLine + written - 1 + ContextLines);
    }

    /// <summary><c>42:a3</c>, also with the code after it, as a line and its hash; null when it is not an anchor.</summary>
    internal static (int Line, string Hash)? ParseAnchor(string? anchor)
    {
        var parts = (anchor ?? "").Split('|')[0].Trim().Split(':');
        return parts.Length == 2 && int.TryParse(parts[0], out var line) && parts[1].Trim() is { Length: 2 } hash ? (line, hash) : null;
    }

    /// <summary>Two hex digits of the line without the spaces around it, so an indentation read wrong does not refuse the edit.</summary>
    internal static string HashOf(string line)
    {
        // FNV-1a: the same in every process, unlike string.GetHashCode.
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(line.Trim()))
            hash = unchecked((hash ^ b) * 16777619u);
        return ((byte)(hash ^ hash >> 8 ^ hash >> 16 ^ hash >> 24)).ToString("x2");
    }

    /// <summary>The lines from <paramref name="first"/> to <paramref name="last"/> that exist, anchored.</summary>
    internal static string Format(IReadOnlyList<string> lines, int first, int last)
    {
        var sb = new StringBuilder();
        for (var i = Math.Max(1, first); i <= Math.Min(lines.Count, last); i++)
            sb.Append(i).Append(':').Append(HashOf(lines[i - 1])).Append("| ").Append(lines[i - 1]).Append('\n');
        return sb.ToString();
    }

    /// <summary>The lines without their breaks; the break at the end of the file does not start another.</summary>
    internal static List<string> Split(string content)
    {
        if (content.Length == 0)
            return [];
        var lines = content.Split('\n').Select(l => l.EndsWith('\r') ? l[..^1] : l).ToList();
        if (lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    /// <summary>Where a line starts; past the last one, the end of the text.</summary>
    private static int OffsetOf(string content, int line)
    {
        var at = 0;
        for (var i = 1; i < line; i++)
        {
            var next = content.IndexOf('\n', at);
            if (next < 0)
                return content.Length;
            at = next + 1;
        }
        return at;
    }

    private static bool Matches(string line, string hash) => string.Equals(HashOf(line), hash?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>The lines to write. Models copy the anchors they read: they go away only when every line has one.</summary>
    private static List<string> WithoutAnchors(string replacement)
    {
        var lines = Split(replacement);
        return lines.Count > 0 && lines.All(l => Anchor().IsMatch(l)) ? [.. lines.Select(l => Anchor().Replace(l, ""))] : lines;
    }
}
