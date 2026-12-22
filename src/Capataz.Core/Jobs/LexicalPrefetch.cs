using System.Text.RegularExpressions;
using Capataz.Core.Git;

namespace Capataz.Core.Jobs;

/// <summary>
/// The files a request probably touches, found without a model: <c>git grep</c> for the words of the request, ranking
/// higher the files that match the rarer words. Only tracked text files are searched.
/// </summary>
public static partial class LexicalPrefetch
{
    private const int MinTermLength = 4;
    private const int MaxTerms = 12;
    private const int MaxHitsPerTerm = 5;
    private const int NameBoost = 3;

    // Function words and the verbs of an order, in Portuguese (without accents) and English.
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ainda", "agora", "antes", "apenas", "aquela", "aquele", "aquilo", "aqui", "cada", "como", "dela", "dele", "delas",
        "deles", "depois", "deve", "devem", "entao", "entre", "essa", "esse", "essas", "esses", "esta", "estao", "estas",
        "este", "estes", "isso", "isto", "mais", "menos", "mesma", "mesmo", "muito", "nunca", "onde", "outra", "outro",
        "outras", "outros", "para", "pela", "pelo", "pelas", "pelos", "pode", "podem", "porem", "porque", "pouco",
        "precisa", "precisam", "quais", "qual", "quando", "quanto", "quem", "sempre", "sendo", "seus", "suas", "sobre",
        "tambem", "toda", "todas", "todo", "todos", "umas",
        "adicione", "adicionar", "altere", "alterar", "arrume", "atualize", "atualizar", "conserte", "consertar",
        "corrija", "corrige", "corrigir", "crie", "criar", "faca", "fazer", "implemente", "implementar", "mude", "mudar",
        "remova", "remover", "renomeie", "troque",
        "about", "after", "also", "because", "been", "before", "being", "between", "could", "does", "doing", "done",
        "each", "every", "from", "have", "into", "just", "less", "more", "most", "must", "need", "needs", "only", "other",
        "over", "please", "same", "should", "some", "such", "than", "that", "their", "them", "then", "there", "they",
        "this", "under", "very", "were", "what", "when", "where", "which", "while", "will", "with", "would", "your",
        "change", "create", "delete", "implement", "make", "makes", "remove", "rename", "update", "write",
    };

    private static readonly HashSet<string> LockFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "package-lock.json", "npm-shrinkwrap.json", "pnpm-lock.yaml", "packages.lock.json", "go.sum",
    };

    [GeneratedRegex(@"[\p{L}\p{Nd}_]+")]
    private static partial Regex Identifier();

    // The words of a CamelCase identifier: an acronym, or a capital (if any) and its lower-case letters.
    [GeneratedRegex(@"\p{Lu}+(?![\p{Ll}])|\p{Lu}?\p{Ll}+")]
    private static partial Regex Word();

    [GeneratedRegex(@"(^|/)(node_modules|dist|build|bin|obj|vendor)/|\.(lock|map|snap)$|\.min\.(js|css)$|"
        + @"\.(designer|g|generated)\.[a-z]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Generated();

    /// <summary>
    /// The identifiers of the request with 4 or more characters, whole and split at CamelCase and "_", without stop
    /// words: at most 12, the longest first.
    /// </summary>
    public static IReadOnlyList<string> Terms(string prompt)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var terms = new List<string>();

        void Add(string term)
        {
            if (term.Length >= MinTermLength && term.Any(char.IsLetter) && !StopWords.Contains(PlainText.Fold(term))
                && seen.Add(term))
                terms.Add(term);
        }

        foreach (Match match in Identifier().Matches(prompt ?? ""))
        {
            Add(match.Value.Trim('_'));
            foreach (Match word in Word().Matches(match.Value))
                Add(word.Value);
        }

        return terms.OrderByDescending(t => t.Length).Take(MaxTerms).ToList();
    }

    /// <summary>
    /// The <paramref name="max"/> files of <paramref name="repoDir"/> that match the request best, as paths relative to
    /// it. Each term adds min(matching lines, 5) / log2(2 + files with the term), three times that when the file name
    /// has the term. Empty when nothing matches or git cannot search there.
    /// </summary>
    public static async Task<IReadOnlyList<string>> RankAsync(string repoDir, string prompt, int max, CancellationToken ct)
    {
        var terms = Terms(prompt);
        if (terms.Count == 0 || max <= 0)
            return [];

        var git = new GitClient();
        var found = await Task.WhenAll(terms.Select(async term => (Term: term, Files: await GrepAsync(git, repoDir, term, ct)
            .ConfigureAwait(false)))).ConfigureAwait(false);

        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (term, files) in found)
        {
            var rarity = 1 / Math.Log2(2 + files.Count);
            foreach (var (path, hits) in files)
            {
                var named = Path.GetFileName(path).Contains(term, StringComparison.OrdinalIgnoreCase);
                scores[path] = scores.GetValueOrDefault(path)
                    + Math.Min(hits, MaxHitsPerTerm) * rarity * (named ? NameBoost : 1);
            }
        }

        return scores.OrderByDescending(s => s.Value).ThenBy(s => s.Key, StringComparer.Ordinal)
            .Select(s => s.Key).Take(max).ToList();
    }

    /// <summary>The files that have the term and how many of their lines do.</summary>
    private static async Task<List<(string Path, int Hits)>> GrepAsync(GitClient git, string repoDir, string term, CancellationToken ct)
    {
        var files = new List<(string, int)>();
        try
        {
            // -I leaves binary files out. Exit code 1 means no match.
            var result = await git.RunAsync(
                repoDir, ["-c", "core.quotepath=false", "grep", "-c", "-i", "-F", "-I", "-e", term], ct).ConfigureAwait(false);
            if (!result.Success)
                return files;
            foreach (var line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var colon = line.LastIndexOf(':');
                if (colon <= 0 || !int.TryParse(line.AsSpan(colon + 1), out var hits))
                    continue;
                var path = line[..colon];
                if (!LockFiles.Contains(Path.GetFileName(path)) && !Generated().IsMatch(path))
                    files.Add((path, hits));
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // The search only helps the plan: it never fails it.
        }

        return files;
    }
}
