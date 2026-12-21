using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Capataz.Core.Memory;

namespace Capataz.Core.Workspaces;

/// <summary>A piece of a document, with the titles it sits under. <see cref="Order"/> is its position in the document.</summary>
public sealed record DocumentSection(int Order, string? DocumentTitle, string? Heading, string Text);

/// <summary>
/// Picks the parts of a long document that talk about a request: the document is split by Markdown heading (or in
/// blocks) and ranked with BM25 in memory. Nothing is stored, so nothing goes stale.
/// </summary>
public static partial class DocumentSections
{
    /// <summary>Largest text of one section; a longer one is split at line ends.</summary>
    public const int MaxBlockChars = 1_500;

    private const double K1 = 1.2;
    private const double B = 0.75;
    private const string Separator = "\n\n";

    /// <summary>
    /// Splits a document by Markdown heading (outside code fences), each part in blocks of at most
    /// <see cref="MaxBlockChars"/> characters. The document title is its first level-1 heading.
    /// </summary>
    public static IReadOnlyList<DocumentSection> Split(string content)
    {
        var sections = new List<DocumentSection>();
        var block = new StringBuilder();
        string? title = null;
        string? heading = null;
        string? fence = null;

        void Flush()
        {
            var text = block.ToString().Trim('\n');
            block.Clear();
            if (!string.IsNullOrWhiteSpace(text))
                sections.Add(new DocumentSection(sections.Count, title, heading, text));
        }

        foreach (var raw in content.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var marker = FenceRegex().Match(line);
            if (marker.Success)
            {
                var found = marker.Groups[1].Value;
                if (fence is null)
                    fence = found;
                else if (found.StartsWith(fence, StringComparison.Ordinal))
                    fence = null;
            }
            else if (fence is null && HeadingRegex().Match(line) is { Success: true } match)
            {
                Flush();
                heading = match.Groups[2].Value;
                if (match.Groups[1].Length == 1)
                    title ??= heading;
                continue;
            }

            while (line.Length > MaxBlockChars)
            {
                Flush();
                var cut = char.IsHighSurrogate(line[MaxBlockChars - 1]) ? MaxBlockChars - 1 : MaxBlockChars;
                block.Append(line, 0, cut);
                Flush();
                line = line[cut..];
            }

            if (block.Length + line.Length + 1 > MaxBlockChars)
                Flush();
            block.Append(line).Append('\n');
        }

        Flush();
        return sections;
    }

    /// <summary>The sections that contain any of the terms, best BM25 score first.</summary>
    public static IReadOnlyList<DocumentSection> Rank(IReadOnlyList<DocumentSection> sections, IReadOnlyList<string> terms)
    {
        if (sections.Count == 0 || terms.Count == 0)
            return [];

        var wanted = terms.Select(Fold).Distinct(StringComparer.Ordinal).ToList();
        var words = sections
            .Select(s => WordRegex().Matches(SearchText.Expand($"{s.DocumentTitle}\n{s.Heading}\n{s.Text}"))
                .Select(m => Fold(m.Value))
                .ToList())
            .ToList();
        var counts = words
            .Select(list => list.GroupBy(w => w, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal))
            .ToList();
        var averageLength = words.Average(w => w.Count);
        var scores = new double[sections.Count];

        foreach (var term in wanted)
        {
            var containing = counts.Count(c => c.ContainsKey(term));
            if (containing == 0)
                continue;

            var idf = Math.Log(1 + (sections.Count - containing + 0.5) / (containing + 0.5));
            for (var i = 0; i < sections.Count; i++)
                if (counts[i].TryGetValue(term, out var frequency))
                    scores[i] += idf * frequency * (K1 + 1) / (frequency + K1 * (1 - B + B * words[i].Count / averageLength));
        }

        return Enumerable.Range(0, sections.Count)
            .Where(i => scores[i] > 0)
            .OrderByDescending(i => scores[i])
            .ThenBy(i => i)
            .Select(i => sections[i])
            .ToList();
    }

    /// <summary>
    /// The sections of <paramref name="content"/> that match <paramref name="query"/>, the best ones that fit in
    /// <paramref name="maxChars"/>, written in document order under their titles; null when none matches or fits.
    /// </summary>
    public static string? Select(string content, string query, string? repoKey, int maxChars)
    {
        var terms = SearchText.Terms(SearchText.Expand(query), repoKey);
        var picked = new List<(int Order, string Text)>();
        var used = 0;

        foreach (var section in Rank(Split(content), terms))
        {
            var text = Format(section);
            var length = text.Length + (picked.Count == 0 ? 0 : Separator.Length);
            if (used + length > maxChars)
                continue;
            picked.Add((section.Order, text));
            used += length;
        }

        return picked.Count == 0 ? null : string.Join(Separator, picked.OrderBy(p => p.Order).Select(p => p.Text));
    }

    private static string Format(DocumentSection section)
    {
        var titles = new[] { section.DocumentTitle, section.Heading }
            .Where(t => !string.IsNullOrEmpty(t))
            .Distinct(StringComparer.Ordinal);
        var label = string.Join(" > ", titles);
        return label.Length == 0 ? section.Text : $"[{label}]\n{section.Text}";
    }

    // Lower case and without accents, as the full-text indexes compare.
    private static string Fold(string word)
    {
        var decomposed = word.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        return string.Concat(decomposed.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark));
    }

    [GeneratedRegex(@"^ {0,3}(#{1,6})[ \t]+(.+?)(?:[ \t]+#+)?[ \t]*$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^ {0,3}(`{3,}|~{3,})")]
    private static partial Regex FenceRegex();

    [GeneratedRegex(@"[\p{L}\p{N}_]+")]
    private static partial Regex WordRegex();
}
