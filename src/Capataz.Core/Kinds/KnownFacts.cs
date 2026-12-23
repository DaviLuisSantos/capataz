using System.Text.RegularExpressions;

namespace Capataz.Core.Kinds;

/// <summary>The values the sources have. Read more freely than the audited text: what is missed here would be a false finding there.</summary>
internal sealed partial class KnownFacts
{
    private const int Timeout = 5000;

    // What may stand before a number the source gives without it: the trunk 0 and the codes of the countries it is mostly used in.
    private static readonly string[] DialPrefixes = ["0", "1", "55", "055", "351"];

    private readonly Dictionary<FactKind, HashSet<string>> _known = Enum.GetValues<FactKind>().ToDictionary(k => k, _ => new HashSet<string>(StringComparer.Ordinal));
    private readonly HashSet<string> _anyYear = new(StringComparer.Ordinal);
    private readonly HashSet<string> _lines = new(StringComparer.Ordinal);
    private readonly List<string> _words = [];

    public KnownFacts(IReadOnlyList<string> texts)
    {
        foreach (var text in texts)
            Read(DeliveredText.Plain(text));
    }

    public bool Has(Fact fact) => fact.Keys.Any(key => fact.Kind switch
    {
        FactKind.Phone => HasPhone(key),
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

    private bool HasPhone(string digits) => _known[FactKind.Phone].Any(known =>
        known.EndsWith(digits, StringComparison.Ordinal)
        || (known.Length >= 8 && digits.EndsWith(known, StringComparison.Ordinal) && DialPrefixes.Contains(digits[..^known.Length])));

    private void Read(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            if (!DraftWord().IsMatch(line))
                continue;
            var words = Words(line);
            _lines.Add(words);
            _words.Add($" {words} ");
        }

        foreach (Match match in FactExtractor.EmailPattern().Matches(text))
            _known[FactKind.Email].Add(match.Value.ToLowerInvariant());
        foreach (Match match in FactExtractor.UrlPattern().Matches(text))
            AddUrl(match.Value);
        foreach (Match match in AnyDomain().Matches(text))
            AddUrl(match.Value);

        foreach (var pattern in new[]
            { FactExtractor.IsoDate(), FactExtractor.NumericDate(), FactExtractor.DayMonth(), FactExtractor.MonthDay(), ShortDate() })
        {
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

        foreach (Match match in FactExtractor.PhonePattern().Matches(text).Concat(DigitRun().Matches(text)))
            _known[FactKind.Phone].Add(FactExtractor.Digits(match.Value));

        foreach (Match match in AnyNumber().Matches(text))
        {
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
        for (var end = url.IndexOfAny(['/', '?', ':']); end >= 0; end = end + 1 < url.Length ? url.IndexOfAny(['/', '?', ':'], end + 1) : -1)
            known.Add(url[..end]);
    }

    private static string Words(string line) => NotWord().Replace(line, " ").Trim();

    [GeneratedRegex(@"\bTODO\b|\bTB[DC]\b|lorem|\[[ \t]*ins[ei]r", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex DraftWord();

    [GeneratedRegex(@"[^\p{L}\p{Nd}]+", RegexOptions.None, Timeout)]
    private static partial Regex NotWord();

    [GeneratedRegex(@"(?<![\w@/.-])(?:[\w-]+\.)+[a-z]{2,}(?:/[^\s<>""'`|\\^{}\[\]()]*)?", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex AnyDomain();

    [GeneratedRegex(@"(?<![\d/.,-])(?<d>\d{1,2})[/-](?<m>\d{1,2})(?![\d/-]|[.,]\d)", RegexOptions.None, Timeout)]
    private static partial Regex ShortDate();

    // "das 8 às 18h", "14 horas", "9 to 5pm".
    [GeneratedRegex(@"(?<![\w:.,/-])(?<h>[01]?\d|2[0-3])(?:\s?(?:horas?|hours?|hrs?|o'clock)\b"
        + @"|(?<range>)(?=\s*(?:às|as|à|a|ao|até|ate|to|until|e|and|-|–|—)\s*\d{1,2}\s?(?:h|:|[ap]\.?m\b)))", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex HourOfRange();

    [GeneratedRegex(@"\(?\d(?:[ \t().-]{0,2}\d){7,14}", RegexOptions.None, Timeout)]
    private static partial Regex DigitRun();

    [GeneratedRegex(@"(?<!\d)(?<num>\d{1,3}(?:[.,]\d{3})+(?:[.,]\d+)?|\d+(?:[.,]\d+)?)"
        + @"(?:(?:\s?(?<scale>mil|milh(?:ão|ões|ao|oes)|bilh(?:ão|ões|ao|oes)|thousand|million|billion|mi|bi)|(?<scale>(?-i:[kKM])))(?!\w))?",
        RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex AnyNumber();
}
