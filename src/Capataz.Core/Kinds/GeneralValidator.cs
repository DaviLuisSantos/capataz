using System.Text.Json;
using System.Text.RegularExpressions;
using Capataz.Core.Artifacts;
using Capataz.Core.Events;

namespace Capataz.Core.Kinds;

/// <summary>
/// The structure of the files a <c>general</c> job wrote: something was delivered, JSON parses, a CSV is a table and the relative
/// links of a Markdown lead somewhere. What the files say is for <see cref="FactualAudit"/>.
/// </summary>
public static partial class GeneralValidator
{
    public const string MissingRule = "output_missing", EmptyRule = "output_empty", JsonRule = "json_invalid",
        CsvHeaderRule = "csv_header", CsvColumnsRule = "csv_columns", CsvQuoteRule = "csv_quote", EncodingRule = "not_utf8", LinkRule = "broken_link";

    // The prompt of a repair keeps the end of a long list.
    private const int MaxFindings = 30, MaxPlaces = 5;
    private const int MaxLinkText = 2000;
    private const int Timeout = 5000;

    /// <param name="written">The outputs this job added or changed.</param>
    /// <param name="outputs">What the job had to deliver.</param>
    /// <param name="exists">Whether a path relative to the repository, with forward slashes, is a file or a folder.</param>
    public static IReadOnlyList<CheckFinding> Run(IReadOnlyList<AuditedText> written, IReadOnlyList<OutputSpec> outputs,
        Func<string, bool> exists)
    {
        // A preview alone delivers nothing, unless previews are all that was asked.
        IReadOnlyList<OutputSpec> wanted = outputs.Where(o => o.Role == ArtifactRoles.Final).ToList();
        if (wanted.Count == 0)
            wanted = outputs;

        var findings = new List<CheckFinding>();
        if (OutputFiles.Of(written.Select(w => w.Path), wanted).Count == 0)
            findings.Add(new CheckFinding("blocking", MissingRule,
                $"This job wrote no output. Write the complete result to a file that matches one of: {string.Join(", ", wanted.Select(o => o.Glob))}."));

        foreach (var (path, raw) in written)
        {
            var content = raw.TrimStart('\uFEFF');
            if (string.IsNullOrWhiteSpace(content))
            {
                findings.Add(new CheckFinding("blocking", EmptyRule, $"{path} is empty.", path));
                continue;
            }
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension is ".json" or ".csv" or ".tsv" && IsUtf16(content))
            {
                findings.Add(new CheckFinding("blocking", EncodingRule, $"{path} is not UTF-8 (it looks like UTF-16): save it as UTF-8.", path));
                continue;
            }
            findings.AddRange(extension switch
            {
                ".json" => Json(path, content),
                ".csv" => Csv(path, content, null),
                ".tsv" => Csv(path, content, '\t'),
                ".md" or ".markdown" => Links(path, content, exists),
                _ => [],
            });
        }

        return findings.Count <= MaxFindings
            ? findings
            : [.. findings.Take(MaxFindings - 1), new CheckFinding("blocking", findings[MaxFindings - 1].Rule,
                $"{findings.Count - MaxFindings + 1} more findings were left out.")];
    }

    /// <summary>Read as UTF-8, UTF-16 has a NUL beside every Latin letter, and a mark at the start that is no character.</summary>
    private static bool IsUtf16(string content) =>
        content.Contains('\0') || content.StartsWith("\uFFFD\uFFFD", StringComparison.Ordinal);

    private static IEnumerable<CheckFinding> Json(string path, string content)
    {
        try
        {
            using var _ = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 512 });
            return [];
        }
        catch (JsonException e)
        {
            return [new CheckFinding("blocking", JsonRule, $"{path}:{e.LineNumber + 1}: not valid JSON: {e.Message}", path)];
        }
    }

    private static IEnumerable<CheckFinding> Csv(string path, string content, char? delimiter)
    {
        // Excel's own way of naming the delimiter, on a line of its own.
        var skipped = 0;
        if (delimiter is null && Separator().Match(content) is { Success: true } named)
        {
            delimiter = named.Groups["char"].Value[0];
            content = content[named.Length..];
            skipped = 1;
        }

        char[] candidates = delimiter is { } known ? [known] : [',', ';', '\t', '|'];
        var tables = candidates.Select(c => CsvTable.Read(content, c)).ToList();
        if (tables[0].Rows.Count == 0 || tables.Any(t => t.Rows[0].Blank))
            return [new CheckFinding("blocking", CsvHeaderRule, $"{path}: the first line has to be the header, and it is blank.", path)];

        // The delimiter splits the header; among several, it is the one that gives every row the same columns.
        var table = tables.Where(t => t.Rows[0].Columns > 1)
                .OrderByDescending(t => t.Consistent).ThenByDescending(t => t.Rows[0].Columns).FirstOrDefault()
            // With a header of one column, a delimiter in every row says that a title took its place.
            ?? tables.FirstOrDefault(t => t.IsBelowTitle)
            ?? CsvTable.Read(content, null);

        if (table.OpenQuoteLine is { } open)
            return [new CheckFinding("blocking", CsvQuoteRule, $"{path}:{open + skipped}: a quote opens here and never closes.", path)];

        var columns = table.Rows[0].Columns;
        var wrong = table.Rows.Skip(1).Where(r => !r.Blank && r.Columns != columns).ToList();
        if (wrong.Count == 0)
            return [];
        var places = string.Join(", ", wrong.Take(MaxPlaces).Select(r => $"line {r.Line + skipped} has {r.Columns}"));
        return [new CheckFinding("blocking", CsvColumnsRule,
            $"{path}: the header has {columns} column(s), but {places}{(wrong.Count > MaxPlaces ? $" and {wrong.Count - MaxPlaces} more rows differ" : "")}. "
            + "Give every row the same columns, and quote the values that hold the delimiter.", path)];
    }

    private static IEnumerable<CheckFinding> Links(string path, string content, Func<string, bool> exists)
    {
        // What is taken out leaves its line breaks, so the lines still count.
        var text = content.Replace("\r\n", "\n");
        text = Fence().Replace(text, Blank);
        text = Comment().Replace(text, Blank);
        text = WithoutIndentedCode(text);
        text = CodeSpan().Replace(text, Blank);

        var lines = new LineIndex(text);
        return InlineLink().Matches(text).Where(m => HasLinkText(text, m.Index)).Concat(Definition().Matches(text))
            .OrderBy(m => m.Index)
            .Select(m => (Line: lines.LineOf(m.Index), Target: (m.Groups["angle"].Success ? m.Groups["angle"] : m.Groups["target"]).Value))
            .Where(link => Relative(link.Target) is { } target && !Leads(path, target, exists))
            .GroupBy(link => link.Target, StringComparer.Ordinal)
            .Select(g => new CheckFinding("blocking", LinkRule,
                $"{path}:{string.Join(", ", g.Select(l => l.Line).Distinct().Take(MaxPlaces))}: the link \"{g.Key}\" leads to no file. "
                + "It is read from the folder of this file: correct it or take the link out.", path));
    }

    /// <summary>Empties the lines of code by indentation: four columns past the text around them, after a blank line.</summary>
    private static string WithoutIndentedCode(string text)
    {
        var lines = text.Split('\n');
        // Where the text of each open list item starts: a line indented up to there belongs to the item.
        var items = new Stack<int>();
        var free = true;
        for (var i = 0; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
            {
                free = true;
                continue;
            }
            var indent = 0;
            foreach (var c in lines[i].TakeWhile(c => c is ' ' or '\t'))
                indent += c == '\t' ? 4 - indent % 4 : 1;
            while (free && items.Count > 0 && indent < items.Peek())
                items.Pop();
            if (free && indent >= (items.Count > 0 ? items.Peek() : 0) + 4)
            {
                lines[i] = "";
                continue;
            }
            var item = ListItem().Match(lines[i]);
            if (item.Success)
            {
                while (items.Count > 0 && indent < items.Peek())
                    items.Pop();
                items.Push(indent + item.Groups["marker"].Length);
            }
            // Only a paragraph goes on in an indented line.
            free = lines[i].TrimStart().StartsWith('#');
        }
        return string.Join('\n', lines);
    }

    /// <summary>
    /// Whether the bracket at <paramref name="close"/> ends the text of a link. Glued to a word, as in <c>a[i](x)</c>, it is
    /// taken for code written in the prose.
    /// </summary>
    private static bool HasLinkText(string text, int close)
    {
        var depth = 0;
        for (var i = close; i >= 0 && close - i <= MaxLinkText; i--)
        {
            if (text[i] is not ('[' or ']') || (i > 0 && text[i - 1] == '\\'))
                continue;
            depth += text[i] == ']' ? 1 : -1;
            if (depth == 0)
                return i == 0 || !(char.IsLetterOrDigit(text[i - 1]) || text[i - 1] is '_' or ']');
        }
        return false;
    }

    /// <summary>The path a link names; null when it is an address, an anchor or nothing.</summary>
    private static string? Relative(string target)
    {
        if (target.StartsWith("//", StringComparison.Ordinal) || Scheme().IsMatch(target))
            return null;
        var end = target.IndexOfAny(['#', '?']);
        var path = Uri.UnescapeDataString(MarkdownEscape().Replace(end < 0 ? target : target[..end], "$1")).Replace('\\', '/');
        return path.Length == 0 ? null : path;
    }

    private static bool Leads(string from, string target, Func<string, bool> exists)
    {
        // A leading slash is the root of the repository.
        var parts = target.StartsWith('/') ? [] : new List<string>(from.Split('/').SkipLast(1));
        foreach (var part in target.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
                continue;
            if (part != "..")
                parts.Add(part);
            else if (parts.Count > 0)
                parts.RemoveAt(parts.Count - 1);
            else
                return false;
        }
        return parts.Count == 0 || exists(string.Join('/', parts));
    }

    private static string Blank(Match match) => " " + new string('\n', match.ValueSpan.Count('\n'));

    [GeneratedRegex(@"\Asep=(?<char>[^\r\n])\r?\n", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex Separator();

    [GeneratedRegex(@"\A\D*\d[\d.]*,\d+\D*\z", RegexOptions.None, Timeout)]
    private static partial Regex DecimalComma();

    // An open fence runs to the end of the text.
    [GeneratedRegex(@"^[ \t>]*(?:[-*+][ \t]+|\d+[.)][ \t]+)?(?<fence>`{3,}|~{3,})[^\n]*(?:\n.*?(?:^[ \t>]*\k<fence>[`~]*[ \t]*$|\z)|\z)",
        RegexOptions.Singleline | RegexOptions.Multiline, Timeout)]
    private static partial Regex Fence();

    [GeneratedRegex(@"\A[ \t]*(?<marker>(?:[-*+]|\d{1,9}[.)])[ \t]+)(?=\S)", RegexOptions.None, Timeout)]
    private static partial Regex ListItem();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline, Timeout)]
    private static partial Regex Comment();

    // A code span may cross a line, never a paragraph.
    [GeneratedRegex(@"(?<!`)(?<ticks>`+)(?!`)(?:(?!\n[ \t]*\n).)+?(?<!`)\k<ticks>(?!`)", RegexOptions.Singleline, Timeout)]
    private static partial Regex CodeSpan();

    // The target may hold one level of parentheses; a title may follow it.
    [GeneratedRegex(@"(?<!\\)\]\([ \t]*(?:<(?<angle>[^<>\n]*)>|(?<target>(?:[^\s()<\\]|\\.|\([^\s()]*\))+))(?:[ \t\n]+(?:""[^""]*""|'[^']*'|\([^()]*\)))?[ \t]*\)",
        RegexOptions.None, Timeout)]
    private static partial Regex InlineLink();

    // "[^1]:" is a footnote, and its text is no link.
    [GeneratedRegex(@"^ {0,3}\[(?!\^)[^\]\n]+\]:[ \t]*(?:<(?<angle>[^<>\n]*)>|(?<target>[^\s<]\S*))[ \t]*(?:""[^""\n]*""|'[^'\n]*'|\([^()\n]*\))?[ \t]*$",
        RegexOptions.Multiline, Timeout)]
    private static partial Regex Definition();

    // Two letters or more: "C:\a.md" is a path of somebody's machine, not an address.
    [GeneratedRegex(@"\A[a-z][a-z0-9+.-]+:", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex Scheme();

    [GeneratedRegex(@"\\([!-/:-@\[-`{-~])", RegexOptions.None, Timeout)]
    private static partial Regex MarkdownEscape();

    private sealed record CsvRow(int Line, int Columns, bool Blank, string Text);

    /// <summary>The rows of a CSV text for one delimiter; a line break inside quotes does not end a row.</summary>
    private sealed record CsvTable(IReadOnlyList<CsvRow> Rows, int? OpenQuoteLine)
    {
        public bool Consistent => OpenQuoteLine is null && Rows.All(r => r.Blank || r.Columns == Rows[0].Columns);

        /// <summary>The rows after the first agree on more than one column, and not for the comma of a decimal.</summary>
        public bool IsBelowTitle
        {
            get
            {
                var body = Rows.Skip(1).Where(r => !r.Blank).ToList();
                return OpenQuoteLine is null && body.Count > 1 && body[0].Columns > 1 && body.All(r => r.Columns == body[0].Columns)
                    && !body.All(r => DecimalComma().IsMatch(r.Text));
            }
        }

        /// <param name="delimiter">Null reads each row as one column.</param>
        public static CsvTable Read(string text, char? delimiter)
        {
            var rows = new List<CsvRow>();
            int line = 1, start = 1, rowStart = 0, columns = 1;
            bool blank = true, fieldStart = true;
            int? quote = null;

            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (quote is not null)
                {
                    if (c == '\n')
                        line++;
                    else if (c == '"' && i + 1 < text.Length && text[i + 1] == '"')
                        i++;
                    else if (c == '"')
                        quote = null;
                }
                else if (c is '\n' or '\r')
                {
                    End(i);
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                        i++;
                    line++;
                    (start, rowStart, columns, blank, fieldStart) = (line, i + 1, 1, true, true);
                }
                else if (c == delimiter)
                {
                    columns++;
                    fieldStart = true;
                }
                else if (c == '"' && fieldStart)
                {
                    quote = line;
                    (blank, fieldStart) = (false, false);
                }
                else
                {
                    blank &= char.IsWhiteSpace(c);
                    fieldStart = false;
                }
            }
            if (rowStart < text.Length)
                End(text.Length);
            return new CsvTable(rows, quote);

            // A header of nothing but delimiters is blank too; below it, such a row still has its columns.
            void End(int end) => rows.Add(new CsvRow(start, columns, blank && (rows.Count == 0 || columns == 1), text[rowStart..end]));
        }
    }
}
