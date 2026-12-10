using System.Text;

namespace Capataz.Core.Stats;

/// <summary>
/// Turns the text of a task into a fixed-length vector whose dot product with another is their similarity (cosine:
/// vectors are L2-normalized; the zero vector for a text with nothing to embed). The bandit's kNN prior
/// (<see cref="KnnPriorIndex"/>) depends only on this interface.
/// <para>
/// The default is <see cref="HashedTextEmbedder"/>, local and without dependencies. A neural embedder (an ONNX
/// sentence model such as all-MiniLM-L6-v2 or multilingual-e5-small, run with Microsoft.ML.OnnxRuntime and its
/// tokenizer) can be plugged in by implementing this interface (mean-pool the last hidden state, L2-normalize) and
/// registering it as the <see cref="ITaskEmbedder"/> singleton in place of the hashed one; nothing else changes.
/// </para>
/// </summary>
public interface ITaskEmbedder
{
    int Dimension { get; }

    float[] Embed(string text);
}

/// <summary>An embedder that can weigh its features by the corpus it will compare (inverse document frequency).</summary>
public interface ICorpusEmbedder : ITaskEmbedder
{
    /// <summary>An embedder fitted to <paramref name="corpus"/>; the texts are only counted, never labelled.</summary>
    ITaskEmbedder Fit(IEnumerable<string> corpus);
}

/// <summary>
/// Hashed TF-IDF over three groups of features: words, word bigrams and character 3- to 5-grams of each word.
/// Text is lower-cased and stripped of accents, so "função" and "funcao" are the same word; Portuguese and English
/// stop words are dropped. Each feature is hashed (FNV-1a, stable across processes) into one of
/// <see cref="Dimension"/> buckets with a hashed sign, which keeps collisions unbiased. Term frequency is sublinear
/// (1 + ln tf); after <see cref="Fit"/>, each bucket is also weighed by its smoothed IDF over the corpus, so the
/// boilerplate every prompt shares counts little. Each group is normalized on its own and then weighed (words 1,
/// bigrams 0.5, character n-grams 1), so a long prompt's many character n-grams do not drown its words.
/// Only the first <see cref="MaxChars"/> characters are read.
/// </summary>
public sealed class HashedTextEmbedder : ICorpusEmbedder
{
    public const int DefaultDimension = 2048;
    public const int MaxChars = 4000;

    private const double WordWeight = 1.0, BigramWeight = 0.5, CharWeight = 1.0;
    private const int MinGram = 3, MaxGram = 5;

    public static HashedTextEmbedder Default { get; } = new();

    private readonly double[]? _idf;

    public HashedTextEmbedder(int dimension = DefaultDimension) : this(dimension, null) { }

    private HashedTextEmbedder(int dimension, double[]? idf)
    {
        if (dimension < 16)
            throw new ArgumentOutOfRangeException(nameof(dimension), "At least 16 buckets.");
        Dimension = dimension;
        _idf = idf;
    }

    public int Dimension { get; }

    public ITaskEmbedder Fit(IEnumerable<string> corpus)
    {
        var df = new int[Dimension];
        var documents = 0;
        var seen = new HashSet<int>();
        foreach (var text in corpus)
        {
            documents++;
            seen.Clear();
            foreach (var group in Features(text))
                seen.UnionWith(group.Keys);
            foreach (var bucket in seen)
                df[bucket]++;
        }

        var idf = new double[Dimension];
        for (var i = 0; i < Dimension; i++)
            idf[i] = Math.Log((1.0 + documents) / (1.0 + df[i])) + 1;
        return new HashedTextEmbedder(Dimension, idf);
    }

    public float[] Embed(string text)
    {
        var vector = new double[Dimension];
        var groups = Features(text);
        double[] weights = [WordWeight, BigramWeight, CharWeight];
        for (var g = 0; g < groups.Length; g++)
        {
            var group = groups[g];
            if (group.Count == 0)
                continue;
            var values = new Dictionary<int, double>(group.Count);
            foreach (var (bucket, (sign, tf)) in group)
                values[bucket] = sign * (1 + Math.Log(tf)) * (_idf?[bucket] ?? 1);
            var norm = Math.Sqrt(values.Values.Sum(v => v * v));
            if (norm <= 0)
                continue;
            foreach (var (bucket, value) in values)
                vector[bucket] += weights[g] * value / norm;
        }

        return Normalize(vector);
    }

    /// <summary>Cosine of two vectors of the same embedder (their dot product).</summary>
    public static double Similarity(float[] a, float[] b)
    {
        if (a.Length != b.Length)
            throw new ArgumentException("Vectors of different dimensions.");
        double dot = 0;
        for (var i = 0; i < a.Length; i++)
            dot += a[i] * b[i];
        return dot;
    }

    /// <summary>Words, bigrams and character n-grams: bucket to (sign, count). Hash collisions add up.</summary>
    private Dictionary<int, (int Sign, int Count)>[] Features(string text)
    {
        var words = TextTokenizer.Words(text.Length > MaxChars ? text[..MaxChars] : text);
        var groups = new[]
        {
            new Dictionary<int, (int, int)>(), new Dictionary<int, (int, int)>(), new Dictionary<int, (int, int)>(),
        };
        string? previous = null;
        foreach (var word in words)
        {
            Add(groups[0], "w:" + word);
            if (previous is not null)
                Add(groups[1], "b:" + previous + " " + word);
            previous = word;

            var padded = "<" + word + ">";
            for (var n = MinGram; n <= MaxGram; n++)
            for (var i = 0; i + n <= padded.Length; i++)
                Add(groups[2], "c:" + padded.Substring(i, n));
        }

        return groups;
    }

    private void Add(Dictionary<int, (int Sign, int Count)> group, string feature)
    {
        var hash = Fnv1a(feature);
        var bucket = (int)(hash % (uint)Dimension);
        var sign = (hash >> 63) == 0 ? 1 : -1;
        var (current, count) = group.GetValueOrDefault(bucket, (sign, 0));
        group[bucket] = (current, count + 1);
    }

    private static ulong Fnv1a(string value)
    {
        var hash = 14695981039346656037UL;
        foreach (var c in value)
        {
            hash ^= c;
            hash *= 1099511628211UL;
        }

        // FNV's high bits mix poorly on short inputs: a final avalanche (splitmix64) spreads them.
        hash ^= hash >> 30;
        hash *= 0xbf58476d1ce4e5b9UL;
        hash ^= hash >> 27;
        hash *= 0x94d049bb133111ebUL;
        hash ^= hash >> 31;
        return hash;
    }

    private static float[] Normalize(double[] vector)
    {
        var norm = Math.Sqrt(vector.Sum(v => v * v));
        var result = new float[vector.Length];
        if (norm <= 0)
            return result;
        for (var i = 0; i < vector.Length; i++)
            result[i] = (float)(vector[i] / norm);
        return result;
    }
}

/// <summary>Lower-case, accent-free words of two or more letters or digits, without Portuguese and English stop words.</summary>
public static class TextTokenizer
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        // English
        "the", "a", "an", "and", "or", "of", "to", "in", "on", "for", "with", "by", "at", "from", "as", "is", "are",
        "be", "it", "its", "this", "that", "these", "those", "do", "does", "not", "no", "but", "if", "then", "so",
        "can", "should", "will", "would", "into", "than", "there", "their", "them", "they", "we", "you", "your",
        "our", "has", "have", "was", "were", "been", "all", "any", "only", "also", "please",
        // Portuguese (accents already stripped)
        "de", "da", "do", "das", "dos", "em", "no", "na", "nos", "nas", "um", "uma", "uns", "umas", "e", "ou", "o",
        "os", "as", "que", "para", "por", "com", "sem", "se", "ao", "aos", "pelo", "pela", "pelos", "pelas", "mais",
        "como", "mas", "ja", "nao", "sim", "esse", "essa", "este", "esta", "isso", "isto", "eu", "voce", "ele",
        "ela", "seu", "sua", "meu", "minha", "foi", "ser", "ter", "tem", "sao", "pra", "favor",
    };

    public static List<string> Words(string text)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        foreach (var c in text)
        {
            // Combining accents (text already decomposed) are skipped.
            if (c is >= '̀' and <= 'ͯ')
                continue;
            if (char.IsLetterOrDigit(c))
            {
                current.Append(Fold(char.ToLowerInvariant(c)));
                continue;
            }

            Flush();
        }

        Flush();
        return words;

        void Flush()
        {
            if (current.Length >= 2)
            {
                var word = current.ToString();
                if (!StopWords.Contains(word))
                    words.Add(word);
            }

            current.Clear();
        }
    }

    /// <summary>
    /// The base letter of an accented Latin one. A table, not Unicode normalization: the server runs with invariant
    /// globalization, where <see cref="string.Normalize()"/> may not decompose.
    /// </summary>
    private static char Fold(char c) => c switch
    {
        'à' or 'á' or 'â' or 'ã' or 'ä' or 'å' => 'a',
        'ç' => 'c',
        'è' or 'é' or 'ê' or 'ë' => 'e',
        'ì' or 'í' or 'î' or 'ï' => 'i',
        'ñ' => 'n',
        'ò' or 'ó' or 'ô' or 'õ' or 'ö' => 'o',
        'ù' or 'ú' or 'û' or 'ü' => 'u',
        'ý' or 'ÿ' => 'y',
        _ => c,
    };
}
