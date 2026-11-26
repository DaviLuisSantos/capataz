using System.Text;

namespace Capataz.Core.Jobs;

/// <summary>
/// Lower-case text without accents, for matching requests. It maps the letters itself: the published binary runs with
/// invariant globalization, where <see cref="string.Normalize()"/> does not decompose them.
/// </summary>
public static class PlainText
{
    // Position by position: each accented letter of Portuguese (and Spanish) and the letter it folds to.
    private const string Accented = "áàâãäéèêëíìîïóòôõöúùûüçñ";
    private const string Folded = "aaaaaeeeeiiiiooooouuuucn";

    public static string Fold(string text)
    {
        var plain = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            // Combining marks: text that arrives already decomposed (macOS file names, some editors).
            if (c is >= '̀' and <= 'ͯ')
                continue;
            var lower = char.ToLowerInvariant(c);
            var index = Accented.IndexOf(lower);
            plain.Append(index < 0 ? lower : Folded[index]);
        }
        return plain.ToString();
    }
}
