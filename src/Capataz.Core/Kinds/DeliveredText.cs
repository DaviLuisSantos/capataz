using System.Text;
using System.Text.RegularExpressions;

namespace Capataz.Core.Kinds;

/// <summary>What a reader of the delivery reads of a source file: styling, configuration and comments are taken out, lines stay.</summary>
internal static partial class DeliveredText
{
    /// <summary>Stands for what was taken out, so that what is on its two sides does not become one word.</summary>
    internal const char Gap = '\u0001';

    private const int Timeout = 5000;

    public static string Of(string path, string content)
    {
        var text = content.TrimStart('\uFEFF').Replace("\r\n", "\n");
        text = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".md" or ".markdown" => Markdown(text),
            ".html" or ".htm" or ".svg" => Html(text),
            ".typ" => new TypstText(text).Read(),
            ".json" => Cells(SchemaKey().Replace(text, Blank), ',', escapes: true),
            ".csv" => Cells(text, Delimiter(text), escapes: false),
            ".tsv" => Cells(text, '\t', escapes: false),
            _ => text,
        };
        return Plain(text);
    }

    /// <summary>The same characters however they were escaped. Keeps the lines.</summary>
    internal static string Plain(string text) => Escape().Replace(text, "$1")
        .Replace('\u00A0', ' ').Replace('\u202F', ' ').Replace("&nbsp;", " ").Replace("&amp;", "&");

    private static string Markdown(string text)
    {
        // A Marp header or footer is printed on every page; the rest of the front matter is not.
        text = FrontMatter().Replace(text, m => Printed(m.Value), 1);
        text = StyleFence().Replace(text, Blank);
        // Marp also takes them in a comment, for one page or from it on.
        text = HtmlComment().Replace(text, m => Gap + Printed(m.Value[4..^3]) + Gap);
        text = Html(text);
        text = ImageText().Replace(text, "!" + Gap);
        return ListNumber().Replace(text, "$1" + Gap);
    }

    /// <summary>The header and the footer of a block of YAML, with the lines each one takes; the other lines are left empty.</summary>
    private static string Printed(string yaml)
    {
        var lines = yaml.Split('\n');
        int? owner = null;
        var printed = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim(' ', '\t');
            if (line.Length == 0)
                continue;
            // What comes after the mark that opens a comment is at its margin.
            var indent = i == 0 ? 0 : lines[i].Length - lines[i].TrimStart(' ', '\t').Length;
            if (owner is null || indent <= owner)
            {
                owner = indent;
                printed = PrintedField().IsMatch(line);
                line = PrintedField().Replace(line, Gap.ToString());
            }
            lines[i] = printed ? line : "";
        }
        return string.Join('\n', lines);
    }

    /// <summary>What separates the cells of a table: the mark its first line has the most; a <see cref="Gap"/> when it has none.</summary>
    private static char Delimiter(string text)
    {
        var first = Quoted().Replace(text.TrimStart('\n').Split('\n')[0], "");
        return new[] { Gap, ',', ';', '\t', '|' }.MaxBy(mark => first.Count(c => c == mark));
    }

    /// <summary>Puts a <see cref="Gap"/> in the place of each separator that is not inside quotes.</summary>
    /// <param name="escapes">Whether a quote inside a text comes after a backslash, as in JSON, or is doubled.</param>
    private static string Cells(string text, char separator, bool escapes)
    {
        var cells = text.ToCharArray();
        var quoted = false;
        var start = true;
        for (var i = 0; i < cells.Length; i++)
        {
            var c = cells[i];
            if (quoted)
            {
                if (escapes && c == '\\')
                    i++;
                else if (c == '"')
                    quoted = false;
            }
            else if (c == '"' && (escapes || start || cells[i - 1] == '"'))
            {
                quoted = true;
            }
            else if (c == separator)
            {
                cells[i] = Gap;
            }
            start = !quoted && (c == separator || c == '\n' || (start && c == ' '));
        }
        return new string(cells);
    }

    private static string Html(string text)
    {
        text = HtmlComment().Replace(text, Blank);
        text = StyleElement().Replace(text, Blank);
        return Tag().Replace(text, m =>
        {
            // The address of a font or of a style sheet says nothing to the reader.
            var kept = m.Groups["name"].Value.ToLowerInvariant() is "link" or "meta" or "script" or "style"
                ? ""
                : string.Join(Gap, Address().Matches(m.Value).Select(a => a.Groups["url"].Value.Replace("\n", "")));
            return Gap + kept + Blank(m);
        });
    }

    private static string Blank(Match match) => Gap + new string('\n', match.ValueSpan.Count('\n'));

    [GeneratedRegex(@"\\([@$._%*#&+()\[\]-])", RegexOptions.None, Timeout)]
    private static partial Regex Escape();

    [GeneratedRegex(@"\A---[ \t]*\n.*?\n---[ \t]*(?=\n|\z)", RegexOptions.Singleline, Timeout)]
    private static partial Regex FrontMatter();

    [GeneratedRegex(@"^_?(?:header|footer)[ \t]*:", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex PrintedField();

    [GeneratedRegex(@"^[ \t]*(?<fence>`{3,}|~{3,})[ \t]*(?:css|scss|sass|less)\b.*?^[ \t]*\k<fence>",
        RegexOptions.Singleline | RegexOptions.Multiline | RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex StyleFence();

    // In Marp it holds sizes ("bg right:40%"), and no page shows it.
    [GeneratedRegex(@"!\[[^\]\n]*\]", RegexOptions.None, Timeout)]
    private static partial Regex ImageText();

    [GeneratedRegex(@"^([ \t>]*)\d+[.)](?=[ \t])", RegexOptions.Multiline, Timeout)]
    private static partial Regex ListNumber();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline, Timeout)]
    private static partial Regex HtmlComment();

    [GeneratedRegex(@"<(?<name>style|script)\b[^>]*>.*?</\k<name>\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex StyleElement();

    [GeneratedRegex(@"</?(?<name>[a-zA-Z][\w-]*)(?:\s[^<>]*)?/?>", RegexOptions.None, Timeout)]
    private static partial Regex Tag();

    [GeneratedRegex(@"\b(?:href|src)\s*=\s*(?:""(?<url>[^""]*)""|'(?<url>[^']*)')", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex Address();

    [GeneratedRegex(@"""[^""]*""", RegexOptions.None, Timeout)]
    private static partial Regex Quoted();

    [GeneratedRegex(@"""\$(?:schema|id|ref)""\s*:\s*""[^""]*""", RegexOptions.None, Timeout)]
    private static partial Regex SchemaKey();

    /// <summary>
    /// Tells the content of a Typst file from its code: of the code only the strings and the content blocks (<c>[...]</c>) are
    /// read, so a width or a color is never taken for a figure.
    /// </summary>
    private sealed class TypstText(string text)
    {
        // Each content block inside code goes one call deeper; past this the rest is read as plain text.
        private const int MaxDepth = 100;

        private static readonly HashSet<string> Statements =
            ["let", "set", "show", "import", "include", "if", "for", "while", "context", "return"];

        private readonly StringBuilder _out = new(text.Length);
        private int _at;

        public string Read()
        {
            Content(0);
            return _out.ToString();
        }

        /// <summary>Reads content up to the bracket that closes it, or to the end at the top level.</summary>
        private void Content(int depth)
        {
            var brackets = 0;
            while (_at < text.Length)
            {
                var c = text[_at];
                if (SkipComment())
                    continue;
                if (c == '\\' && _at + 1 < text.Length)
                {
                    _out.Append(c).Append(text[_at + 1]);
                    _at += 2;
                }
                else if (c == '`')
                {
                    Raw();
                }
                else if (c == '#' && depth < MaxDepth)
                {
                    _at++;
                    _out.Append(Gap);
                    Expression(depth);
                }
                else if (c == ']' && depth > 0 && brackets == 0)
                {
                    _at++;
                    _out.Append(Gap);
                    return;
                }
                else
                {
                    brackets += c == '[' ? 1 : c == ']' && brackets > 0 ? -1 : 0;
                    _out.Append(c);
                    _at++;
                }
            }
        }

        private void Raw()
        {
            var ticks = 1;
            while (_at + ticks < text.Length && text[_at + ticks] == '`')
                ticks++;
            // Two are an empty one.
            var end = ticks == 2 ? _at + 2 : text.IndexOf(new string('`', ticks), _at + ticks, StringComparison.Ordinal);
            end = end < 0 ? _at + ticks : ticks == 2 ? end : end + ticks;
            _out.Append(text, _at, end - _at);
            _at = end;
        }

        /// <summary>What follows a <c>#</c>: a statement up to the end of its line, or a call with its arguments.</summary>
        private void Expression(int depth)
        {
            var name = Identifier();
            if (Statements.Contains(name))
            {
                Code(depth, statement: true);
                return;
            }
            while (_at < text.Length)
            {
                var c = text[_at];
                if (c is '(' or '{')
                    Code(depth, statement: false);
                else if (c == '[')
                    Block(depth);
                else if (c == '"')
                    Text();
                else if (c == '.' && _at + 1 < text.Length && char.IsLetter(text[_at + 1]))
                {
                    _at++;
                    Identifier();
                }
                else
                    return;
            }
        }

        /// <summary>Code up to the parenthesis that closes it or, in a statement, to the end of the line or of the block it is in.</summary>
        private void Code(int depth, bool statement)
        {
            var open = 0;
            while (_at < text.Length)
            {
                var c = text[_at];
                if (SkipComment())
                    continue;
                if (statement && open == 0 && (c is '\n' or ';' or ']'))
                    return;
                if (c == '[')
                {
                    Block(depth);
                    continue;
                }
                if (c == '"')
                {
                    Text();
                    continue;
                }
                _at++;
                if (c == '\n')
                    _out.Append(c);
                open = Math.Max(0, open + (c is '(' or '{' ? 1 : c is ')' or '}' ? -1 : 0));
                if (!statement && open == 0)
                    break;
            }
            _out.Append(Gap);
        }

        private void Block(int depth)
        {
            _at++;
            _out.Append(Gap);
            Content(depth + 1);
        }

        private void Text()
        {
            _out.Append(Gap);
            for (_at++; _at < text.Length && text[_at] != '"'; _at++)
            {
                if (text[_at] == '\\' && _at + 1 < text.Length)
                    _at++;
                _out.Append(text[_at]);
            }
            _at++;
            _out.Append(Gap);
        }

        private string Identifier()
        {
            var start = _at;
            while (_at < text.Length && (char.IsLetterOrDigit(text[_at]) || text[_at] is '_' or '-'))
                _at++;
            return text[start.._at];
        }

        // The slashes of an address are not a comment.
        private bool SkipComment()
        {
            if (text[_at] != '/' || _at + 1 >= text.Length || (_at > 0 && text[_at - 1] == ':'))
                return false;
            var end = text[_at + 1] switch
            {
                '/' => text.IndexOf('\n', _at),
                '*' => text.IndexOf("*/", _at + 2, StringComparison.Ordinal) is >= 0 and var close ? close + 2 : -1,
                _ => _at,
            };
            if (end == _at)
                return false;
            end = end < 0 ? text.Length : end;
            _out.Append(Gap).Append('\n', text.AsSpan(_at, end - _at).Count('\n'));
            _at = end;
            return true;
        }
    }
}
