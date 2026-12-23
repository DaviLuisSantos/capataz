using System.Globalization;
using System.Text.RegularExpressions;

namespace Capataz.Core.Kinds;

/// <summary><see cref="LocalNumber"/> has the form of a phone with no area code, and nothing around it says that it is one.</summary>
internal enum FactKind { Email, Url, Phone, LocalNumber, Date, Time, Number }

/// <summary>One verifiable value of a text.</summary>
/// <param name="Keys">What it may mean, normalized: any one of them being known is enough.</param>
internal sealed record Fact(FactKind Kind, string Text, int Index, IReadOnlyList<string> Keys)
{
    public bool IsContact => Kind is FactKind.Email or FactKind.Url or FactKind.Phone;
}

/// <summary>Finds the values that can be compared with a source, each reduced to one form whatever its spelling.</summary>
internal static partial class FactExtractor
{
    private const int Timeout = 5000;
    private const int MaxPages = 500;
    private const RegexOptions Loose = RegexOptions.IgnoreCase;

    // Names of formats, not places: they are addresses only in form.
    private static readonly string[] NamespaceHosts = ["json-schema.org", "schema.org", "purl.org", "ns.adobe.com"];

    private static readonly Dictionary<string, int> Months = new(StringComparer.OrdinalIgnoreCase)
    {
        ["jan"] = 1, ["fev"] = 2, ["feb"] = 2, ["mar"] = 3, ["abr"] = 4, ["apr"] = 4, ["mai"] = 5, ["may"] = 5, ["jun"] = 6, ["jul"] = 7,
        ["ago"] = 8, ["aug"] = 8, ["set"] = 9, ["sep"] = 9, ["out"] = 10, ["oct"] = 10, ["nov"] = 11, ["dez"] = 12, ["dec"] = 12,
    };

    /// <summary>The facts of a text to audit. What only looks like one (a version, a list number, a year alone) is left out.</summary>
    /// <param name="path">The extension says where the name of a value is: in the first line of a table, in a key.</param>
    public static IReadOnlyList<Fact> Facts(string text, string path = "")
    {
        var facts = new List<Fact>();
        var cues = new PhoneCues(text, path);
        // Each kind is taken out of the text before the next one looks at it: an address has digits, a phone looks like a figure.
        var rest = text.ToCharArray();

        void Take(Regex pattern, Func<Match, Fact?> read)
        {
            foreach (Match match in pattern.Matches(new string(rest)))
            {
                if (read(match) is { } fact)
                {
                    if (fact != Range)
                        facts.Add(fact);
                }
                else if (pattern != UrlPattern())
                    continue;
                for (var i = match.Index; i < match.Index + match.Length; i++)
                    rest[i] = rest[i] == '\n' ? '\n' : DeliveredText.Gap;
            }
        }

        Take(UrlPattern(), ReadUrl);
        Take(EmailPattern(), m => m.Value.StartsWith("git@", StringComparison.OrdinalIgnoreCase)
            ? null : new Fact(FactKind.Email, m.Value, m.Index, [m.Value.ToLowerInvariant()]));
        Take(DomainPattern(), ReadUrl);
        foreach (var pattern in new[] { IsoDate(), NumericDate(), DayMonth(), MonthDay() })
            Take(pattern, m => DateKeys(m) is { Count: > 0 } keys ? new Fact(FactKind.Date, m.Value.Trim(), m.Index, keys) : null);
        Take(ClockTime(), m => TimeKey(m) is { } key ? new Fact(FactKind.Time, m.Value.Trim(), m.Index, [key]) : null);
        Take(PhonePattern(), m => ReadPhone(m, cues));
        Take(NumberPattern(), m => ReadNumber(m, text));
        return facts;
    }

    /// <summary><c>Button</c>: it may also be the name of a command of a program, such as "[Insert Table]".</summary>
    public static IEnumerable<(string Text, int Index, bool Button)> DraftMarkers(string text)
    {
        // A board with the columns TODO and DONE names a state of the work, not a gap in the text.
        var board = BoardColumn().IsMatch(text);
        return DraftPattern().Matches(text)
            .Where(m => !board || !m.Groups["alone"].Success)
            .Select(m => (m.Value.Trim(), m.Index + m.Value.Length - m.Value.TrimStart().Length, MenuItem().IsMatch(m.Value)));
    }

    /// <summary>Host and path without what does not change the place; null when it is not one a reader can visit.</summary>
    internal static string? NormalizeUrl(string url)
    {
        var text = TrimUrl(url).ToLowerInvariant();
        text = text[(text.IndexOf("://", StringComparison.Ordinal) is >= 0 and var scheme ? scheme + 3 : 0)..];
        text = text.Split('#')[0];
        if (text.StartsWith("www.", StringComparison.Ordinal))
            text = text[4..];
        text = text.TrimEnd('/');
        var host = text.Split('/', '?', ':')[0];
        return !host.Contains('.') || !host.Any(char.IsLetter) || host.EndsWith(".localhost", StringComparison.Ordinal) ? null : text;
    }

    /// <summary>The ways to read a figure: "1.234" is a thousand in Portuguese and a little over one in English.</summary>
    internal static IEnumerable<decimal> Values(string number)
    {
        var separators = number.Where(c => c is '.' or ',').ToList();
        var candidates = new List<string>();
        if (separators.Distinct().Count() == 2)
        {
            var mark = separators[^1];
            candidates.Add(number.Replace(mark == '.' ? "," : ".", "").Replace(mark, '.'));
        }
        else if (separators.Count == 0)
        {
            candidates.Add(number);
        }
        else
        {
            if (separators.Count == 1)
                candidates.Add(number.Replace(',', '.'));
            if (Grouped().IsMatch(number))
                candidates.Add(number.Replace(".", "").Replace(",", ""));
        }

        foreach (var candidate in candidates)
        {
            if (decimal.TryParse(candidate, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
                yield return value;
        }
    }

    /// <summary>The figure as text, the same for 12,50 and 12.5.</summary>
    internal static string Key(decimal value) => value.ToString("0.############", CultureInfo.InvariantCulture);

    internal static decimal Scale(string name) => name.ToLowerInvariant() switch
    {
        "" => 1,
        "mil" or "k" or "thousand" => 1_000,
        "bi" or "billion" => 1_000_000_000,
        var scale when scale.StartsWith("bilh", StringComparison.Ordinal) => 1_000_000_000,
        _ => 1_000_000,
    };

    internal static string Digits(string text) => string.Concat(text.Where(char.IsAsciiDigit));

    /// <summary>
    /// "2026-03-12", or "03-12" for a date with no year. More than one when the order of day and month is not known.
    /// </summary>
    internal static IReadOnlyList<string> DateKeys(Match match)
    {
        var name = match.Groups["name"].Value;
        var hasYear = match.Groups["y"].Success;
        var first = int.Parse(match.Groups["d"].ValueSpan, CultureInfo.InvariantCulture);
        if (name.Length > 0)
        {
            // "sold out 10", "you may 12": the names that are also words need something else that says it is a date.
            var clear = hasYear || match.Groups["of"].Success || (name.Length > 3 && char.IsUpper(name[0])) || name is "May"
                || match.Groups["pt"].Success;
            return clear && Date(match, Months[name[..3]], first) is { } key ? [key] : [];
        }

        var second = int.Parse(match.Groups["m"].ValueSpan, CultureInfo.InvariantCulture);
        return new[] { Date(match, second, first), match.Groups["iso"].Success ? null : Date(match, first, second) }.OfType<string>().Distinct().ToList();
    }

    private static string? Date(Match match, int month, int day)
    {
        if (month is < 1 or > 12 || day is < 1 or > 31)
            return null;
        if (!match.Groups["y"].Success)
            return $"{month:00}-{day:00}";
        var year = int.Parse(match.Groups["y"].ValueSpan, CultureInfo.InvariantCulture);
        return $"{(year < 100 ? 2000 + year : year):0000}-{month:00}-{day:00}";
    }

    internal static string? TimeKey(Match match)
    {
        var hour = int.Parse(match.Groups["h"].ValueSpan, CultureInfo.InvariantCulture);
        var half = match.Groups["half"].Value.ToLowerInvariant();
        if (half.StartsWith('p') && hour < 12)
            hour += 12;
        else if (half.StartsWith('a') && hour == 12)
            hour = 0;
        // 24h is a length of time.
        return hour > 23 ? null : $"{hour:00}:{(match.Groups["min"].Success ? match.Groups["min"].Value : "00")}";
    }

    internal static string TrimUrl(string url) => url.TrimEnd('.', ',', ';', ':', '!', '?', '*', '_', '~', '…');

    private static Fact? ReadUrl(Match match)
    {
        var shown = TrimUrl(match.Value);
        if (NormalizeUrl(shown) is not { } url)
            return null;
        var host = url.Split('/', '?', ':')[0];
        if (NamespaceHosts.Contains(host) || host.StartsWith("schemas.", StringComparison.Ordinal) || NamespacePath().IsMatch(url))
            return null;
        // The address of a chat is a phone number; the message it opens with is not part of it.
        return ChatNumber().Match(Uri.UnescapeDataString(url)) is { Success: true } chat && Digits(chat.Groups["number"].Value) is { Length: >= 8 } phone
            ? new Fact(FactKind.Phone, shown, match.Index, [phone])
            : new Fact(FactKind.Url, shown, match.Index, [url]);
    }

    // Years or pages: read, and nothing to look for.
    private static readonly Fact Range = new(FactKind.LocalNumber, "", 0, []);

    private static Fact? ReadPhone(Match match, PhoneCues cues)
    {
        var digits = Digits(match.Value);
        if (digits.Length is < 8 or > 15)
            return null;
        // "2019-2020" is a period, and an ISSN has the form of a local number.
        if (IsYear(digits[^8..^4]) && IsYear(digits[^4..]) && !match.Value.Contains('(') && !match.Value.Contains('+'))
            return Range;
        var kind = FactKind.Phone;
        // With no area code it has the form of a range, of an order number, of an ISSN: only what is around it says it is a phone.
        if (LocalNumber().IsMatch(match.Value))
        {
            var (from, to) = match.Length == 9 ? (int.Parse(digits[..4], CultureInfo.InvariantCulture), int.Parse(digits[4..], CultureInfo.InvariantCulture)) : (0, 0);
            if (from is >= 1000 and < 2100 && to is >= 1000 and < 2100 && from < to)
                return Range;
            if (!cues.Has(match))
            {
                if (from < to && to - from <= MaxPages && !cues.HasWeak(match))
                    return Range;
                kind = FactKind.LocalNumber;
            }
        }
        return new Fact(kind, match.Value.Trim(), match.Index, [digits]);
    }

    private static Fact? ReadNumber(Match match, string text)
    {
        var number = match.Groups["num"].Value;
        var unit = match.Groups["unit"].Value;
        var percent = unit.StartsWith('%') || unit.StartsWith("p", StringComparison.OrdinalIgnoreCase);
        var measured = match.Groups["currency"].Success || unit.Length > 0 || match.Groups["scale"].Success;
        if (!measured)
        {
            // Alone, only a figure that nobody writes as a label: "1.234" or "15000", not "3", "2.5", "2026" or part of a code.
            var before = match.Index > 0 ? text[match.Index - 1] : ' ';
            var after = match.Index + match.Length < text.Length ? text[match.Index + match.Length] : ' ';
            if (before is '-' or '/' or '\\' || after is '-' or '/' or '\\' || (!Grouped().IsMatch(number) && (number.Length < 4 || !number.All(char.IsAsciiDigit) || IsYear(number))))
                return null;
        }

        var scale = Scale(match.Groups["scale"].Value);
        var values = Values(number).Select(v => v * scale).ToList();
        // "100% artesanal" states no measure.
        if (values.Count == 0 || (percent && values[0] is 0 or 100))
            return null;
        // A share written as 0.45 in a table is the 45% of the text.
        return new Fact(FactKind.Number, match.Value.Trim(), match.Index,
            [.. values.Select(Key), .. percent ? values.Select(v => Key(v / 100)) : []]);
    }

    private static bool IsYear(string digits) => digits.Length == 4 && digits[..2] is "19" or "20";

    // ---- also used to read the sources ----

    [GeneratedRegex(@"(?<!\w)(?:https?://|www\.)[^\s<>""'`|\\^{}\[\]()\u0001,;/?#]+(?:[/?#][^\s<>""'`|\\^{}\[\]()\u0001]*)?", Loose, Timeout)]
    internal static partial Regex UrlPattern();

    [GeneratedRegex(@"(?<![\w.%+-])[\w.%+-]{1,64}@(?:[\w-]+\.)+[a-z]{2,}(?![\w-])", Loose, Timeout)]
    internal static partial Regex EmailPattern();

    [GeneratedRegex(@"(?<![\d-])(?<iso>(?<y>\d{4})-(?<m>\d{2})-(?<d>\d{2}))(?![\d-])", RegexOptions.None, Timeout)]
    internal static partial Regex IsoDate();

    [GeneratedRegex(@"(?<![\d./-])(?<d>\d{1,2})(?<sep>[/.-])(?<m>\d{1,2})\k<sep>(?<y>\d{4}|(?<=/)\d{2})(?![\d/-]|\.\d)", RegexOptions.None, Timeout)]
    internal static partial Regex NumericDate();

    [GeneratedRegex(@"(?<![\w./-])(?<d>\d{1,2})(?:º|°|o|st|nd|rd|th)?(?:(?<of>\s+(?:de|of)\s+|[/-])|\s+)"
        + @"(?<name>(?<pt>janeiro|fevereiro|março|marco|abril|maio|junho|julho|agosto|setembro|outubro|novembro|dezembro)"
        + @"|january|february|march|april|may|june|july|august|september|october|november|december"
        + @"|jan|fev|feb|mar|abr|apr|mai|jun|jul|ago|aug|set|sept|sep|out|oct|nov|dez|dec)\b\.?"
        + @"(?:(?:\s+de\s+|\s+of\s+|[/-]|,?\s+)(?<y>(?:19|20)\d{2})\b)?", Loose, Timeout)]
    internal static partial Regex DayMonth();

    [GeneratedRegex(@"\b(?<name>January|February|March|April|May|June|July|August|September|October|November|December"
        + @"|Jan|Feb|Mar|Apr|Jun|Jul|Aug|Sept|Sep|Oct|Nov|Dec)\.?\s+(?<d>\d{1,2})(?:st|nd|rd|th)?\b(?!:)(?:,?\s+(?<y>(?:19|20)\d{2})\b)?",
        RegexOptions.None, Timeout)]
    internal static partial Regex MonthDay();

    [GeneratedRegex(@"(?<![\w:.,/])(?<h>[01]?\d|2[0-4])(?:(?:\s?h\s?|:)(?<min>[0-5]\d)(?:\s?(?:h|min|hrs?)\b)?(?:\s?(?<half>[ap]\.?m\b\.?))?"
        + @"|\s?(?<half>[ap]\.?m\b\.?)|\s?h)(?![\w:])", Loose, Timeout)]
    internal static partial Regex ClockTime();

    [GeneratedRegex(@"(?<![\w.,/+(-])(?:"
        + @"\+\d{1,3}[ .‐‑–-]?\(?\d{1,4}\)?(?:[ .‐‑–-]?\d{2,5}){1,4}"
        + @"|\(0?\d{2,3}\)[ .‐‑–-]?(?:9[ .‐‑–-]?)?\d{3,5}[ .‐‑–-]?\d{4}"
        + @"|0[38]00[ .‐‑–-]?\d{3}[ .‐‑–-]?\d{3,4}"
        + @"|0?[1-9]\d[ .‐‑–-]9[ .]?\d{4}[ .]\d{4}"
        + @"|(?:0?\d{2}[ .‐‑–-])?(?:9[ .]?)?\d{4}[‐‑–-]\d{4}"
        + @"|\d{3}[.‐‑–-]\d{3}[.‐‑–-]\d{4}"
        + @"|(?<=\b(?:tel|fone|telefone|phone|whatsapp|celular|cel)[.:]{0,2} {0,2})\d[\d .()‐‑–-]{6,}\d"
        + @")(?![\w/-]|[.,]\d)", Loose, Timeout)]
    internal static partial Regex PhonePattern();

    [GeneratedRegex(@"^(?:9[ .]?)?\d{4}[‐‑–-]\d{4}$", RegexOptions.None, Timeout)]
    internal static partial Regex LocalNumber();

    [GeneratedRegex(@"(?<![\w.,/#])(?:(?<currency>R\$|US\$|\$|€|£|\bUSD|\bBRL|\bEUR)\s?)?(?<![\w.,/#])(?<num>\d{1,3}(?:[.,]\d{3})+(?:[.,]\d+)?|\d+(?:[.,]\d+)?)"
        + @"(?:(?:\s?(?<scale>mil|milh(?:ão|ões|ao|oes)|bilh(?:ão|ões|ao|oes)|thousand|million|billion|mi|bi)|(?<scale>(?-i:[kKM])))(?!\w))?"
        + @"(?:\s?(?:de\s)?(?<unit>%|por\scento\b|percent\b|p\.p\.|reais\b|d[óo]lares\b|dollars\b|euros?\b|€|USD\b|BRL\b|EUR\b))?(?!\w|[.,]\d)",
        Loose, Timeout)]
    internal static partial Regex NumberPattern();

    // ---- only to audit ----

    // With no scheme only the endings of real sites, in lower case: "ASP.NET" and "socket.io" are names of products.
    [GeneratedRegex(@"(?<![\w@/.-])(?:[a-z0-9][a-z0-9-]*\.)+(?:(?:com|org|edu|gov)(?:\.[a-z]{2})?|net\.[a-z]{2}|[a-z]{2,5}\.br)(?![\w-]|\.\w)"
        + @"(?:/[^\s<>""'`|\\^{}\[\]()\u0001]*)?", RegexOptions.None, Timeout)]
    private static partial Regex DomainPattern();

    [GeneratedRegex(@"^(?:wa\.me/|(?:api|web)\.whatsapp\.com/[^?]*\?(?:[^&]*&)*?phone=)(?<number>[+\d][\d ().-]*)", RegexOptions.None, Timeout)]
    private static partial Regex ChatNumber();

    [GeneratedRegex(@"^w3\.org/(?:\d{4}|ns)/", RegexOptions.None, Timeout)]
    private static partial Regex NamespacePath();

    [GeneratedRegex(@"^\d{1,3}(?:[.,]\d{3})+(?:[.,]\d+)?$", RegexOptions.None, Timeout)]
    private static partial Regex Grouped();

    [GeneratedRegex(@"^\[[ \t]*(?i:inserir|insira|insert)[ \t]+(?:Table|Image|Picture|Link|Chart|Row|Column|Comment|Page|Break|Symbol|Shape|File|Video|Tabela|Imagem|Gráfico"
        + @"|Linha|Coluna|Comentário|Página|Quebra|Símbolo|Forma|Arquivo|Vídeo)(?:[ \t]+\p{Lu}\w*)*[ \t]*\]$", RegexOptions.None, Timeout)]
    private static partial Regex MenuItem();

    // "todo" is a Portuguese word, also in capitals: TODO is a marker only alone in its place, before a mark, or before a verb.
    [GeneratedRegex(@"(?<alone>\bTODO\b)(?<=(?:^[ \t>*#|_\u0001-]*|\|[ \t]*)TODO)(?=[ \t*_.…\u0001]*(?:$|\|))"
        + @"|(?<!\p{Lu}[ \t])\bTODO(?:\([^()\n]*\))?[ \t]*:"
        + @"|\[[ \t]*TODO\b[^\]\n]{0,200}\](?!\()"
        + @"|\bTODO[ \t]+(?:add|write|fill|insert|check|review|update|confirm|replace|complete|preencher|inserir|completar|revisar|confirmar|adicionar|escrever|incluir|definir)\b"
        + @"|\bTBD\b"
        + @"|\b[Ll][Oo][Rr][Ee][Mm][ \t]+[Ii][Pp][Ss][Uu][Mm]\b"
        // "[Inserir]" is a button of a program. The limit keeps a text full of open brackets from being read over and over.
        + @"|\[[ \t]*(?i:inserir|insira|insert)\b[ \t:]{0,20}[^\]\s:][^\]\n]{0,200}\](?!\()", RegexOptions.Multiline, Timeout)]
    private static partial Regex DraftPattern();

    [GeneratedRegex(@"\b(?:DOING|DONE|IN PROGRESS|Doing|Done|In progress)\b", RegexOptions.None, Timeout)]
    private static partial Regex BoardColumn();
}
