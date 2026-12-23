using System.Text.RegularExpressions;

namespace Capataz.Core.Kinds;

/// <summary>The draft markers a request is about: the TBD flow of a team, a template with fields to fill in.</summary>
internal static partial class DraftSubjects
{
    private const int Timeout = 5000;

    public static IReadOnlySet<string> Of(IReadOnlyList<string> request)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in request)
        {
            // "Leave no TBD" and "replace the lorem ipsum" ask for the opposite.
            foreach (Match match in Marker().Matches(text))
            {
                if (!Refused().IsMatch(text[Math.Max(0, match.Index - 60)..match.Index]))
                    found.Add(KindOf(match.Value));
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
    [GeneratedRegex(@"\bTODO\b(?![ \t]+(?:O|A|MUNDO|DIA|ANO|MÊS)\b)|\bTBD\b|\b(?i:lorem)\b|\[[ \t]*(?i:inserir|insira|insert)\b", RegexOptions.None, Timeout)]
    private static partial Regex Marker();

    [GeneratedRegex(@"\b(?:sem|não|nao|nunca|nenhum|evite|remov\w+|retir\w+|tir[ea]r?|troque|trocar|substitu\w+|preench[ae]\w*|complete|resolv\w+|elimin\w+"
        + @"|not|never|without|avoid|don't|replac\w+|fill|delet\w+|fix)\b[^.;:!?\n]*$|\bno[ \t]+$", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex Refused();
}
