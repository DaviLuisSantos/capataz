using System.Text.RegularExpressions;

namespace Capataz.Core.Kinds;

/// <summary>
/// Whether something says that a number is a phone: a word of its sentence, the title of its column (Markdown, CSV) or its key (JSON).
/// The heuristic is frozen (no real error found in 23 measured jobs): a new case needs a measured real error.
/// </summary>
internal sealed partial class PhoneCues
{
    private const int Timeout = 5000;
    private const int Before = 40, After = 15, Sentence = 200;

    private readonly string _text;
    private readonly LineIndex _lines;
    private readonly char _separator;
    private readonly bool _firstLineIsHeader;
    // By line of the table, from 1, the titles of its columns.
    private readonly Dictionary<int, string[]> _headers = [];
    private readonly List<(int End, string Name)> _keys = [];

    public PhoneCues(string text, string path)
    {
        _text = text;
        _lines = new LineIndex(text);
        var extension = Path.GetExtension(path).ToLowerInvariant();
        _firstLineIsHeader = extension is ".csv" or ".tsv";
        _separator = _firstLineIsHeader ? DeliveredText.Gap : '|';
        if (_firstLineIsHeader)
            _headers[1] = _lines.TextAt(0).Split(_separator);
        else if (extension is ".md" or ".markdown")
            ReadTables();
        else if (extension == ".json")
            _keys.AddRange(Key().Matches(text).Select(m => (m.Index + m.Length, m.Groups["key"].Value)));
    }

    public bool Has(Match number)
    {
        var (before, after) = Around(number, Before, After);
        return IsCue(before) || IsCue(after) || NamesOf(number.Index).Any(name => IsCue(name) || ContactName().IsMatch(Spaced(name)))
            || (WeakCue().IsMatch(Spaced(before)) && !IsMeasure(number));
    }

    /// <summary>Whether a common word that may speak of a phone is in the sentence, the title of the column or the key.</summary>
    public bool HasWeak(Match number)
    {
        var (before, after) = Around(number, Sentence, Sentence);
        return NamesOf(number.Index).Append(before).Append(after).Any(text => WeakWord().IsMatch(Spaced(text)));
    }

    private string[] NamesOf(int index) => [KeyOf(index)?.Name ?? "", ColumnOf(index)];

    /// <summary>What the sentence says before and after the number, up to a number of characters.</summary>
    private (string Before, string After) Around(Match number, int most, int mostAfter)
    {
        var end = number.Index + number.Length;
        // What comes before the key belongs to another value.
        var start = Math.Max(Math.Max(0, number.Index - most), KeyOf(number.Index)?.End ?? 0);
        var before = _text[start..number.Index];
        before = before[(before.LastIndexOf('\n') + 1)..];
        if (SentenceEnd().Matches(before) is { Count: > 0 } ends)
            before = before[(ends[^1].Index + 1)..];
        var after = _text[end..Math.Min(_text.Length, end + mostAfter)];
        after = after[..(AfterEnd().Match(after) is { Success: true } stop ? stop.Index : after.Length)];
        return (before, after);
    }

    private (int End, string Name)? KeyOf(int index)
    {
        var (low, high) = (0, _keys.Count);
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (_keys[middle].End <= index)
                low = middle + 1;
            else
                high = middle;
        }
        return low == 0 ? null : _keys[low - 1];
    }

    private string ColumnOf(int index)
    {
        var line = _lines.LineOf(index);
        if (!_headers.TryGetValue(_firstLineIsHeader ? 1 : line, out var titles))
            return "";
        var row = _text[_lines.StartOf(line)..index];
        var column = (_firstLineIsHeader ? row : Row(row)).Count(c => c == _separator);
        return column < titles.Length ? titles[column] : "";
    }

    private void ReadTables()
    {
        var lines = _text.Split('\n');
        string[]? titles = null;
        for (var i = 1; i < lines.Length; i++)
        {
            if (!lines[i].Contains('|'))
                titles = null;
            else if (Divider().IsMatch(lines[i]))
                titles = Row(lines[i - 1]).Split('|');
            else if (titles is not null)
                _headers[i + 1] = titles;
        }
    }

    /// <summary>Without the mark that may open the row.</summary>
    private static string Row(string line) => line.TrimStart(' ', '\t', '>') is ['|', .. var rest] ? rest : line;

    // "telefone_comercial" and "phoneNumber" are two words each.
    private static string Spaced(string text) => WordStart().Replace(text, " ").Replace('_', ' ');

    private static bool IsCue(string text) => Cue().IsMatch(Spaced(text));

    /// <summary>"1500-2500 toneladas": from less to more, of something.</summary>
    private bool IsMeasure(Match number) =>
        number.Length == 9 && string.CompareOrdinal(number.Value, 0, number.Value, 5, 4) < 0
        && NextWord().IsMatch(Around(number, 0, Before).After);

    [GeneratedRegex(@"\b(?:tel|fones?|telefones?|celular|cel|whats(?:app)?|zap|lig(?:ue|ar)|phones?|call|mobile|sac|disque"
        + @"|fale[ \t]+conosco)\b", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex Cue();

    // Common words of a report too: they say it only right before the number.
    [GeneratedRegex(@"\b(?:central|atendimento|reservas?|contatos?)(?:[ \t]+de[ \t]+(?:atendimento|reservas?|contatos?))?"
        + @"(?:[ \t*]*:[ \t*]*|[ \t*]+(?:(?:pelo|no|via)[ \t*]+)?)$", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex WeakCue();

    [GeneratedRegex(@"\b(?:central|atendimento|reservas?|contatos?)\b", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex WeakWord();

    // "Contato", "contato_comercial"; "Custo por contato" and "Contato com clientes" are figures.
    [GeneratedRegex(@"^\W*contato\b(?!\s+com\b)", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex ContactName();

    // A connective is no measure: "ou no balcão", "de segunda a sexta". "De" anything else is one: "de soja", "de janeiro a março".
    [GeneratedRegex(@"^(?:[ \t]+(?:e|ou)[ \t]+\d{4}[‐‑–-]\d{4})*[ \t]+(?!(?:e|ou(?![ \t]+(?:mais|menos)\b))\b"
        + @"|(?:d(?:e|as)[ \t]+)?(?:(?:segunda|ter[çc]a|quarta|quinta|sexta|s[áa]bado|domingo|seg|ter|qua|qui|sex|s[áa]b|dom)\b"
        + @"|\d{1,2}(?:[ \t]*h|:|[ \t]+[àa]s\b)))\p{L}", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex NextWord();

    [GeneratedRegex(@"(?<=\p{Ll})(?=\p{Lu})", RegexOptions.None, Timeout)]
    private static partial Regex WordStart();

    // The dot of "tel." ends no sentence.
    [GeneratedRegex(@"(?<!\b(?:tel|cel|fone))[.!?](?=\s)", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"[.!?](?=\s|$)|[\n|""\u0001]", RegexOptions.None, Timeout)]
    private static partial Regex AfterEnd();

    [GeneratedRegex(@"^[ \t>]*\|?[ \t]*:?-+:?[ \t]*(?:\|[ \t]*:?-+:?[ \t]*)*\|?[ \t]*$", RegexOptions.None, Timeout)]
    private static partial Regex Divider();

    [GeneratedRegex(@"""(?<key>[^""\n]{1,80})""\s*:", RegexOptions.None, Timeout)]
    private static partial Regex Key();
}
