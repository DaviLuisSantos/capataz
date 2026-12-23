using System.Text.RegularExpressions;

namespace Capataz.Core.Kinds;

/// <summary>The values the sources have. Read more freely than the audited text: what is missed here would be a false finding there.</summary>
internal sealed partial class KnownFacts
{
    private const int Timeout = 5000;

    private const int MinPhone = 8, MaxPhone = 13, MaxDigits = 15;

    // What may stand before a number the source gives without it: the trunk 0 and the codes of the countries it is mostly used in,
    // each with the shortest number that already has its area code. 55 is also an area code.
    private static readonly (string Prefix, int Shortest)[] DialPrefixes = [("0", 10), ("1", 10), ("55", 10), ("055", 10), ("351", 9)];

    // Each number and its endings, as the digits after a 1 that keeps the zeros in front.
    private readonly HashSet<long> _phones = [];
    private readonly Dictionary<FactKind, HashSet<string>> _known = Enum.GetValues<FactKind>().ToDictionary(k => k, _ => new HashSet<string>(StringComparer.Ordinal));
    private readonly HashSet<string> _anyYear = new(StringComparer.Ordinal);
    private readonly HashSet<string> _lines = new(StringComparer.Ordinal);
    private readonly List<string> _words = [];

    public KnownFacts(IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        foreach (var text in texts)
            Read(DeliveredText.Plain(text), ct);
    }

    public bool Has(Fact fact) => fact.Keys.Any(key => fact.Kind switch
    {
        FactKind.Phone or FactKind.LocalNumber => HasPhone(key) || IsKnownRange(fact.Text),
        // The year is often left for the reader to complete, in the request and in the document.
        FactKind.Date => key.Length > 5
            ? _known[FactKind.Date].Contains(key) || _known[FactKind.Date].Contains(key[5..])
            : _anyYear.Contains(key),
        _ => _known[fact.Kind].Contains(key),
    });

    /// <summary>Whether a source has the same line, or, when it is more than one word, the same words in a line of its own.</summary>
    public bool HasLine(string line)
    {
        var words = Words(line);
        return _lines.Contains(words) || (words.Contains(' ') && _words.Any(w => w.Contains($" {words} ", StringComparison.Ordinal)));
    }

    public bool HasNumber(decimal value) => _known[FactKind.Number].Contains(FactExtractor.Key(value));

    private bool HasPhone(string digits) => _phones.Contains(PhoneKey(digits))
        || DialPrefixes.Any(p => digits.Length >= p.Prefix.Length + p.Shortest && digits.StartsWith(p.Prefix, StringComparison.Ordinal)
            && _phones.Contains(PhoneKey(digits.AsSpan(p.Prefix.Length))));

    /// <summary>"1500-2500" beside the word "contact" is still a range when both its ends were given.</summary>
    private bool IsKnownRange(string text) => FactExtractor.LocalNumber().IsMatch(text) && text.Length == 9
        && _known[FactKind.Number].Contains(text[..4].TrimStart('0')) && _known[FactKind.Number].Contains(text[^4..].TrimStart('0'));

    private static long PhoneKey(ReadOnlySpan<char> digits)
    {
        var key = 1L;
        foreach (var digit in digits)
            key = key * 10 + (digit - '0');
        return key;
    }

    /// <summary>
    /// Numbers side by side cannot be told apart by their spaces, so every run of whole groups that has the length of a phone counts
    /// as one, with its endings.
    /// </summary>
    private void AddPhones(string text)
    {
        var digits = new List<char>();
        var ends = new HashSet<int>();
        var gap = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            var c = i < text.Length ? text[i] : '\n';
            if (char.IsAsciiDigit(c))
            {
                if (gap > 0)
                    ends.Add(digits.Count);
                digits.Add(c);
                gap = 0;
            }
            else if (digits.Count > 0 && (++gap > 3 || c is not (' ' or '\t' or '(' or ')' or '.' or '-' or '‐' or '‑' or '–')))
            {
                Flush();
            }
        }

        void Flush()
        {
            ends.Add(digits.Count);
            var run = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(digits);
            for (var start = 0; start + MinPhone <= run.Length; start++)
            {
                for (var end = start + MinPhone; end <= Math.Min(run.Length, start + MaxPhone); end++)
                {
                    if (ends.Contains(end))
                        _phones.Add(PhoneKey(run[start..end]));
                }
            }
            digits.Clear();
            ends.Clear();
            gap = 0;
        }
    }

    private void Read(string text, CancellationToken ct)
    {
        // Each pass over a few megabytes takes a second or so.
        foreach (var line in text.Split('\n'))
        {
            if (!DraftWord().IsMatch(line))
                continue;
            var words = Words(line);
            _lines.Add(words);
            _words.Add($" {words} ");
        }

        ct.ThrowIfCancellationRequested();
        foreach (Match match in FactExtractor.EmailPattern().Matches(text))
            _known[FactKind.Email].Add(match.Value.ToLowerInvariant());
        foreach (Match match in FactExtractor.UrlPattern().Matches(text))
            AddUrl(match.Value);
        foreach (Match match in AnyDomain().Matches(text))
            AddUrl(match.Value);

        foreach (var pattern in new[]
            { FactExtractor.IsoDate(), FactExtractor.NumericDate(), FactExtractor.DayMonth(), FactExtractor.MonthDay(), ShortDate(), ShortYearDate(), YearFirstDate() })
        {
            ct.ThrowIfCancellationRequested();
            foreach (Match match in pattern.Matches(text))
            {
                foreach (var key in FactExtractor.DateKeys(match))
                {
                    _known[FactKind.Date].Add(key);
                    _anyYear.Add(key.Length > 5 ? key[5..] : key);
                }
            }
        }

        foreach (Match match in FactExtractor.ClockTime().Matches(text).Concat(HourOfRange().Matches(text)))
        {
            if (FactExtractor.TimeKey(match) is not { } key)
                continue;
            _known[FactKind.Time].Add(key);
            // "from 2 to 5pm" says it once for both.
            if (!match.Groups["half"].Success && match.Groups["range"].Success && int.Parse(key.AsSpan(0, 2)) is < 12 and var hour)
                _known[FactKind.Time].Add($"{hour + 12}{key[2..]}");
        }

        ct.ThrowIfCancellationRequested();
        AddPhones(text);
        ct.ThrowIfCancellationRequested();
        foreach (Match match in FactExtractor.PhonePattern().Matches(text))
        {
            if (FactExtractor.Digits(match.Value) is { Length: >= MinPhone and <= MaxDigits } digits)
                _phones.Add(PhoneKey(digits));
        }

        foreach (Match match in AnyNumber().Matches(text))
        {
            ct.ThrowIfCancellationRequested();
            // The columns of a table may be separated by what separates the digits elsewhere.
            foreach (var part in match.Groups["num"].Value.Split('.', ','))
                _known[FactKind.Number].UnionWith(FactExtractor.Values(part).Select(FactExtractor.Key));
            foreach (var value in FactExtractor.Values(match.Groups["num"].Value))
            {
                _known[FactKind.Number].Add(FactExtractor.Key(value));
                if (match.Groups["scale"].Success)
                    _known[FactKind.Number].Add(FactExtractor.Key(value * FactExtractor.Scale(match.Groups["scale"].Value)));
            }
        }
    }

    /// <summary>The address and the ones above it: whoever gave a page gave its site. Not the other way round.</summary>
    private void AddUrl(string text)
    {
        if (FactExtractor.NormalizeUrl(text) is not { } url)
            return;
        var known = _known[FactKind.Url];
        known.Add(url);
        // In a table the next cell comes right after it.
        char[] marks = ['/', '?', ':', ',', ';'];
        for (var end = url.IndexOfAny(marks); end >= 0; end = end + 1 < url.Length ? url.IndexOfAny(marks, end + 1) : -1)
            known.Add(url[..end]);
    }

    private static string Words(string line) => NotWord().Replace(line, " ").Trim();

    [GeneratedRegex(@"\bTODO\b|\bTBD\b|lorem|\[[ \t]*ins[ei]r", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex DraftWord();

    [GeneratedRegex(@"[^\p{L}\p{Nd}]+", RegexOptions.None, Timeout)]
    private static partial Regex NotWord();

    [GeneratedRegex(@"(?<![\w@/.-])(?:[\w-]+\.)+[a-z]{2,}(?:/[^\s<>""'`|\\^{}\[\]()]*)?", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex AnyDomain();

    [GeneratedRegex(@"(?<![\d/.,-])(?<d>\d{1,2})[/-](?<m>\d{1,2})(?![\d/-]|[.,]\d)", RegexOptions.None, Timeout)]
    private static partial Regex ShortDate();

    // With a bar it is read in the audited text too; with these it may also be a code there.
    [GeneratedRegex(@"(?<![\w./-])(?<d>\d{1,2})(?<sep>[.-])(?<m>\d{1,2})\k<sep>(?<y>\d{2})(?![\w/-]|\.\d)", RegexOptions.None, Timeout)]
    private static partial Regex ShortYearDate();

    [GeneratedRegex(@"(?<![\w./-])(?<iso>(?<y>(?:19|20)\d{2})(?<sep>[/.])(?<m>\d{1,2})\k<sep>(?<d>\d{1,2}))(?![\d/-]|\.\d)", RegexOptions.None, Timeout)]
    private static partial Regex YearFirstDate();

    // "das 8 às 18h", "14 horas", "9 to 5pm".
    [GeneratedRegex(@"(?<![\w:.,/-])(?<h>[01]?\d|2[0-3])(?:\s?(?:horas?|hours?|hrs?|o'clock)\b"
        + @"|(?<range>)(?=\s*(?:às|as|à|a|ao|até|ate|to|until|e|and|-|–|—)\s*\d{1,2}\s?(?:h|:|[ap]\.?m\b)))", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex HourOfRange();

    [GeneratedRegex(@"(?<!\d)(?<num>\d{1,3}(?:[.,]\d{3})+(?!\d)(?:[.,]\d+)?|\d+(?:[.,]\d+)?)"
        + @"(?:(?:\s?(?<scale>mil|milh(?:ão|ões|ao|oes)|bilh(?:ão|ões|ao|oes)|thousand|million|billion|mi|bi)|(?<scale>(?-i:[kKM])))(?!\w))?",
        RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex AnyNumber();
}
