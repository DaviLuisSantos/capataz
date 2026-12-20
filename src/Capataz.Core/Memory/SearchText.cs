using System.Text.RegularExpressions;

namespace Capataz.Core.Memory;

/// <summary>Text preparation for the full-text indexes (search_text and search_trigram) and their queries.</summary>
public static partial class SearchText
{
    private const int MinTermLength = 4;

    // Only words of MinTermLength letters or more: shorter ones are dropped before this list is read.
    private static readonly HashSet<string> CommonWords = new(StringComparer.Ordinal)
    {
        // pt
        "agora", "ainda", "antes", "apenas", "aquela", "aquele", "aquilo", "aqui", "assim", "cada", "caso", "como",
        "contra", "dela", "delas", "dele", "deles", "depois", "desde", "deve", "devem", "duma", "eles", "elas", "então",
        "entao", "entre", "essa", "essas", "esse", "esses", "esta", "está", "estamos", "estão", "estao", "estar",
        "estas", "estava", "este", "estes", "favor", "faça", "faca", "fazer", "feito", "isso", "isto", "mais", "menos",
        "mesma", "mesmo", "muita", "muito", "nossa", "nosso", "numa", "onde", "outra", "outras", "outro", "outros",
        "para", "pela", "pelas", "pelo", "pelos", "pode", "podem", "porque", "porquê", "precisa", "preciso", "quais",
        "qual", "quando", "quem", "quer", "quero", "seja", "sejam", "sendo", "será", "serão", "seus", "sobre",
        "somente", "suas", "também", "tambem", "tendo", "toda", "todas", "todo", "todos", "você", "voce",
        // en
        "about", "after", "also", "because", "been", "before", "being", "between", "could", "does", "done", "each",
        "every", "from", "have", "here", "into", "just", "less", "like", "make", "more", "most", "must", "need",
        "needs", "only", "other", "over", "please", "same", "should", "some", "such", "than", "that", "their", "them",
        "then", "there", "these", "they", "this", "those", "under", "very", "want", "were", "what", "when", "where",
        "which", "while", "will", "with", "would", "your",
    };

    /// <summary>
    /// The text followed by the parts of its camelCase, PascalCase and snake_case words, so that the full-text index
    /// finds <c>GetUserById</c> by "user". A text without such words comes back as it is.
    /// </summary>
    public static string Expand(string text)
    {
        if (string.IsNullOrEmpty(text))
            return "";

        var parts = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match word in WordRegex().Matches(text))
        {
            var split = PartRegex().Matches(word.Value);
            if (split.Count < 2)
                continue;
            foreach (Match part in split)
                if (seen.Add(part.Value))
                    parts.Add(part.Value);
        }

        return parts.Count == 0 ? text : text + "\n" + string.Join(' ', parts);
    }

    /// <summary>
    /// The words of <paramref name="text"/> worth searching for: four characters or more, lower case, each once, without
    /// common Portuguese and English words and without the name of the repository (the last segment of its key).
    /// </summary>
    public static IReadOnlyList<string> Terms(string? text, string? repoKey)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        var repoName = (repoKey ?? "").TrimEnd('/', '\\');
        repoName = repoName[(repoName.LastIndexOfAny(['/', '\\']) + 1)..].ToLowerInvariant();
        var excluded = new HashSet<string>(WordRegex().Matches(repoName).Select(m => m.Value), StringComparer.Ordinal);

        return WordRegex().Matches(text)
            .Select(m => m.Value.ToLowerInvariant())
            .Where(w => w.Length >= MinTermLength && !CommonWords.Contains(w) && !excluded.Contains(w))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// An FTS5 query matching any of the terms, each one quoted so that it is never read as syntax; null when there is
    /// nothing to search for.
    /// </summary>
    public static string? MatchAny(IReadOnlyList<string> terms)
    {
        var quoted = terms
            .Select(t => t.Replace("\0", ""))
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => "\"" + t.Replace("\"", "\"\"") + "\"")
            .ToList();
        return quoted.Count == 0 ? null : string.Join(" OR ", quoted);
    }

    [GeneratedRegex(@"[\p{L}\p{N}_]+")]
    private static partial Regex WordRegex();

    // An acronym (stopping before the capital of the next word), a capitalized or lower-case word, or digits alone.
    [GeneratedRegex(@"\p{Lu}+(?!\p{Ll})\p{N}*|\p{Lu}?\p{Ll}+\p{N}*|\p{Lo}+\p{N}*|\p{N}+")]
    private static partial Regex PartRegex();
}
