using Capataz.Core.Api;
using Capataz.Core.Contracts;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>Finds the answers that have every word of a search, whatever the case and the accents.</summary>
public static class AnswerSearch
{
    /// <summary>A search shorter than this matches almost every answer and finds nothing.</summary>
    public const int MinLength = 3;
    private const int MaxWords = 10;
    private const int Before = 50;
    private const int After = 110;

    /// <summary>The latest answers first, one per job, at most <paramref name="limit"/> (up to 50).</summary>
    public static async Task<IReadOnlyList<AnswerHit>> FindAsync(IEventStore store, string? query, int limit, CancellationToken ct)
    {
        var words = Fold(query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Distinct().Take(MaxWords).ToArray();
        var hits = new List<AnswerHit>();
        if (words.Sum(w => w.Length) < MinLength)
            return hits;
        limit = Math.Clamp(limit, 1, 50);
        var found = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var message in store.ReadFinalMessagesAsync(ct).ConfigureAwait(false))
        {
            if (found.Contains(message.JobId) || !HasAll(Fold(message.Text), words))
                continue;
            // The lines a worker ends with for Capataz are not part of the answer.
            var text = WorkerStatus.Parse(message.Text).Message ?? "";
            var folded = Fold(text);
            if (!HasAll(folded, words))
                continue;
            found.Add(message.JobId);
            hits.Add(new AnswerHit(message.JobId, Snippet(text, folded.IndexOf(words[0], StringComparison.Ordinal)), message.OccurredAt));
            if (hits.Count == limit)
                break;
        }
        return hits;
    }

    private static bool HasAll(string folded, string[] words) => words.All(w => folded.Contains(w, StringComparison.Ordinal));

    private static string Snippet(string text, int at)
    {
        var start = Math.Max(0, at - Before);
        var end = Math.Min(text.Length, at + After);
        // Whole words at both ends, unless the word is longer than the margin.
        if (start > 0 && text.IndexOfAny([' ', '\n'], start, at - start) is var space and >= 0)
            start = space + 1;
        if (end < text.Length && text.LastIndexOfAny([' ', '\n'], end - 1, end - at) is var last && last > at)
            end = last;
        var line = string.Join(' ', text[start..end].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return (start > 0 ? "… " : "") + line + (end < text.Length ? " …" : "");
    }

    /// <summary>Lower case and without accents. Positions stay valid, except after an accent written as a mark of its own.</summary>
    private static string Fold(string text) => AccentFolding.Fold(text).ToLowerInvariant();
}
