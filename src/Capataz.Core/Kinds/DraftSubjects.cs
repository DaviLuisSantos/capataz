using System.Text.RegularExpressions;

namespace Capataz.Core.Kinds;

/// <summary>The draft markers people wrote about: the TBD flow of a team, a template with fields to fill in.</summary>
internal static partial class DraftSubjects
{
    private const int Timeout = 5000;

    /// <summary>
    /// The kinds of marker the request mentions. True when it only refuses them ("no TBD left"): any other mention may be the
    /// subject of the delivery.
    /// </summary>
    public static IReadOnlyDictionary<string, bool> Of(IReadOnlyList<string> request)
    {
        var found = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var text in request)
        {
            var refused = false;
            var last = 0;
            foreach (Match match in Marker().Matches(text))
            {
                var before = text[Math.Max(last, match.Index - 60)..match.Index];
                var after = text[(match.Index + match.Length)..Math.Min(text.Length, match.Index + match.Length + 20)];
                // "sem TODO, TBD ou lorem ipsum" refuses the three.
                refused = Refusal().IsMatch(before) || (NoBefore().IsMatch(before) && LeftAfter().IsMatch(after))
                    || (refused && AlsoRefused().IsMatch(before));
                last = match.Index + match.Length;
                var kind = KindOf(match.Value);
                found[kind] = refused && found.GetValueOrDefault(kind, true);
            }
        }
        return found;
    }

    public static string KindOf(string marker) =>
        marker.Contains("lorem", StringComparison.OrdinalIgnoreCase) ? "lorem"
        : marker.Contains("TODO", StringComparison.Ordinal) ? "todo"
        : marker.Contains("TBD", StringComparison.Ordinal) ? "tbd"
        : "field";

    // "TODO O TIME" is the Portuguese word in capitals.
    [GeneratedRegex(@"\bTODOs?\b(?![ \t]+(?:O|A|MUNDO|DIA|ANO|MÊS)\b)|\bTBDs?\b|\b(?i:lorem(?:[ \t]+ipsum)?)\b|\[[ \t]*(?i:inserir|insira|insert)\b", RegexOptions.None, Timeout)]
    private static partial Regex Marker();

    [GeneratedRegex(@"\b(?:sem|without|leave[ \t]+no|(?:não|nao|nunca)[ \t]+(?:deix|us)(?:e|ar)|(?:don't|do[ \t]+not|never)[ \t]+(?:leave|use))"
        + @"(?:[ \t]+(?:nenhum|qualquer|any|um|o))?[ \t]+[""'`“*]*$", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex Refusal();

    // Alone it is also the Portuguese "in the".
    [GeneratedRegex(@"\bno[ \t]+[""'`“*]*$", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex NoBefore();

    [GeneratedRegex(@"^[""'`”*]*[ \t]+(?:left|remaining|anywhere)\b", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex LeftAfter();

    [GeneratedRegex(@"^[""'`”*]*[ \t]*(?:,|/|\b(?:ou|nem|e|or|nor|and)\b)(?:[ \t]*\b(?:ou|nem|e|or|nor|and)\b)?[ \t]*[""'`“*]*$", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex AlsoRefused();
}
