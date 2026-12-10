using Capataz.Core.Events;
using Capataz.Core.Persistence;

namespace Capataz.Core.Stats;

/// <summary>One recorded duel: <paramref name="Winner"/> beat <paramref name="Loser"/> (worker names) in a task of this kind.</summary>
public sealed record DuelResult(string Winner, string Loser, string TaskKind, DateTimeOffset At);

/// <summary>The fitted strength of a worker and how many duels it played.</summary>
public sealed record DuelScore(string Worker, double Score, int Duels, int Wins);

/// <summary>
/// Bradley-Terry scores by the minorization-maximization algorithm (Hunter 2004): P(i beats j) = s_i / (s_i + s_j), and
/// each round sets s_i = W_i / sum_j n_ij / (s_i + s_j) (W_i the wins of i, n_ij the duels between i and j). Every worker
/// also plays <c>smoothing</c> virtual games, half of them won, against a virtual worker of score 1: a weak prior that keeps
/// a worker that never won (or never lost) finite. Scores are scaled to a geometric mean of 1, so 1 is the average worker
/// and s/(s+1) is the chance of beating it.
/// </summary>
public static class BradleyTerry
{
    public static IReadOnlyList<DuelScore> Fit(
        IEnumerable<DuelResult> results, double smoothing = 1, int maxIterations = 500, double tolerance = 1e-9)
    {
        var games = new Dictionary<(string, string), double>();
        var wins = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var duels = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in results)
        {
            if (string.Equals(r.Winner, r.Loser, StringComparison.OrdinalIgnoreCase))
                continue;
            var (a, b) = (r.Winner.ToLowerInvariant(), r.Loser.ToLowerInvariant());
            var pair = string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a);
            games[pair] = games.GetValueOrDefault(pair) + 1;
            wins[a] = wins.GetValueOrDefault(a) + 1;
            wins.TryAdd(b, 0);
            duels[a] = duels.GetValueOrDefault(a) + 1;
            duels[b] = duels.GetValueOrDefault(b) + 1;
        }

        var names = wins.Keys.Order(StringComparer.Ordinal).ToList();
        if (names.Count == 0)
            return [];

        var virtualGames = Math.Max(0, smoothing);
        // The wins of each worker, plus half of its virtual games; the virtual opponent adds to the denominators.
        var rivals = names.ToDictionary(n => n, _ => new List<(string Other, double Games)>(), StringComparer.Ordinal);
        foreach (var ((a, b), n) in games)
        {
            rivals[a].Add((b, n));
            rivals[b].Add((a, n));
        }

        var score = names.ToDictionary(n => n, _ => 1.0, StringComparer.Ordinal);
        for (var round = 0; round < maxIterations; round++)
        {
            var next = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var name in names)
            {
                var si = score[name];
                var denominator = rivals[name].Sum(r => r.Games / (si + score[r.Other]))
                    + virtualGames / (si + 1);
                next[name] = denominator > 0 ? Math.Max(1e-12, (wins[name] + virtualGames / 2) / denominator) : si;
            }

            // With the virtual opponent as anchor the scale is fixed; without it the scale is free and is pinned each round.
            if (virtualGames <= 0)
            {
                var pinned = Math.Exp(next.Values.Average(Math.Log));
                foreach (var name in names)
                    next[name] /= pinned;
            }

            var change = names.Max(n => Math.Abs(next[n] - score[n]));
            score = next;
            if (change < tolerance)
                break;
        }

        var mean = Math.Exp(score.Values.Average(Math.Log));
        foreach (var name in names)
            score[name] /= mean;

        return [.. names
            .Select(n => new DuelScore(n, score[n], duels.GetValueOrDefault(n), (int)wins[n]))
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.Worker, StringComparer.Ordinal)];
    }
}

/// <summary>What the duels say about the workers: global scores and the scores of each task kind.</summary>
public sealed record DuelReport(
    int Duels, IReadOnlyList<DuelScore> Global, IReadOnlyDictionary<string, IReadOnlyList<DuelScore>> ByKind)
{
    public static readonly DuelReport Empty = new(0, [], new Dictionary<string, IReadOnlyList<DuelScore>>());

    public static DuelReport Build(IReadOnlyList<DuelResult> results, double smoothing) => new(
        results.Count,
        BradleyTerry.Fit(results, smoothing),
        results.GroupBy(r => r.TaskKind, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => BradleyTerry.Fit(g, smoothing), StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The prior the bandit gets for a worker: (successes, failures) pseudo-counts of <paramref name="strength"/> runs with
    /// the success share s/(s+1) of its score. Zero without enough duels, without a strength or for an unknown worker.
    /// </summary>
    public (double S, double F) PriorFor(string worker, int minDuels, double strength)
    {
        if (strength <= 0 || Duels < Math.Max(1, minDuels))
            return default;
        var score = Global.FirstOrDefault(s => string.Equals(s.Worker, worker, StringComparison.OrdinalIgnoreCase));
        if (score is null)
            return default;
        var share = score.Score / (score.Score + 1);
        return (strength * share, strength * (1 - share));
    }
}

public interface IDuelSource
{
    Task<IReadOnlyList<DuelResult>> ResultsAsync(CancellationToken ct);
}

/// <summary>The duels recorded in the event log (<c>duel.recorded</c>).</summary>
public sealed class DuelHistory(IEventStore store) : IDuelSource
{
    public async Task<IReadOnlyList<DuelResult>> ResultsAsync(CancellationToken ct)
    {
        var events = await store.ReadByTypesAsync(
            [JobEventTypes.DuelRecorded], DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        return [.. events.Select(e =>
        {
            var d = e.GetPayload<DuelRecorded>();
            return new DuelResult(d.Winner, d.Loser, d.TaskKind, e.OccurredAt);
        })];
    }
}
