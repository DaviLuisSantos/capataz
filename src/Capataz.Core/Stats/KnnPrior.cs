namespace Capataz.Core.Stats;

/// <summary>How the kNN prior picks and caps its neighbours (<c>Router:Bandit:Knn*</c>).</summary>
public sealed record KnnSettings(int K, double MaxWeight, double MinSimilarity);

/// <summary>
/// The past runs whose prompt is known, embedded once, for the bandit's contextual prior: for a new task and an arm,
/// the <see cref="KnnSettings.K"/> most similar past runs of that arm on the same kind of task (cosine at least
/// <see cref="KnnSettings.MinSimilarity"/>) give their similarity as pseudo-successes or pseudo-failures. Their sum is
/// scaled down to at most <see cref="KnnSettings.MaxWeight"/>, so the prior is worth a few runs at most and the arm's
/// real record outweighs it as it grows. Like <see cref="ScopedArmStats"/>, a "worker:model" arm without runs of its
/// own reads those of its worker without a recorded model, and a run in a throwaway repository counts only for that
/// repository.
/// </summary>
public sealed class KnnPriorIndex
{
    private sealed record Entry(string ArmId, string TaskKind, string RepoKey, bool Success, float[] Vector, DateTimeOffset At);

    private readonly ITaskEmbedder _embedder;
    private readonly Dictionary<(string Arm, string Kind), List<Entry>> _byArm = [];

    private KnnPriorIndex(ITaskEmbedder embedder) => _embedder = embedder;

    public int Count { get; private set; }

    /// <summary>
    /// Runs without a prompt are left out. A corpus-aware embedder is fitted to the prompts of the runs and to
    /// <paramref name="extraCorpus"/> (the texts that will be asked about), never to their outcome.
    /// </summary>
    public static KnnPriorIndex Build(IEnumerable<ArmObservation> past, ITaskEmbedder embedder,
        IEnumerable<string>? extraCorpus = null)
    {
        var runs = past.Where(o => !string.IsNullOrWhiteSpace(o.Prompt)).ToList();
        var fitted = embedder is ICorpusEmbedder corpus
            ? corpus.Fit([.. runs.Select(o => o.Prompt!), .. extraCorpus ?? []])
            : embedder;
        var index = new KnnPriorIndex(fitted);
        foreach (var o in runs)
            index.Add(new Entry(o.ArmId.ToLowerInvariant(), o.TaskKind.ToLowerInvariant(), o.RepoKey, o.Success,
                fitted.Embed(o.Prompt!), o.At));
        return index;
    }

    public float[] Embed(string text) => _embedder.Embed(text);

    /// <summary>Pseudo-counts of each arm for the prompt (zero for an arm without neighbours).</summary>
    public IReadOnlyDictionary<string, (double S, double F)> PseudoCounts(string prompt, string taskKind, string repoKey,
        IEnumerable<string> arms, KnnSettings settings, DateTimeOffset? before = null) =>
        PseudoCounts(Embed(prompt), taskKind, repoKey, arms, settings, before);

    /// <summary>Only runs strictly before <paramref name="before"/> count when it is given (replaying history).</summary>
    public IReadOnlyDictionary<string, (double S, double F)> PseudoCounts(float[] query, string taskKind, string repoKey,
        IEnumerable<string> arms, KnnSettings settings, DateTimeOffset? before = null)
    {
        var result = new Dictionary<string, (double S, double F)>(StringComparer.Ordinal);
        var kind = taskKind.ToLowerInvariant();
        foreach (var armId in arms)
        {
            var arm = armId.ToLowerInvariant();
            var counts = Counts(query, arm, kind, repoKey, settings, before);
            if (counts.S + counts.F <= 0 && ArmIds.Parse(arm) is { Model: not null } parsed)
                counts = Counts(query, parsed.Worker, kind, repoKey, settings, before);
            result[arm] = counts;
        }

        return result;
    }

    private (double S, double F) Counts(float[] query, string arm, string kind, string repoKey, KnnSettings settings,
        DateTimeOffset? before)
    {
        if (settings.K <= 0 || settings.MaxWeight <= 0 || !_byArm.TryGetValue((arm, kind), out var entries))
            return default;

        var nearest = entries
            .Where(e => before is null || e.At < before)
            .Where(e => !ArmStatistics.IsTempRepo(e.RepoKey) || string.Equals(e.RepoKey, repoKey, StringComparison.OrdinalIgnoreCase))
            .Select(e => (Entry: e, Similarity: HashedTextEmbedder.Similarity(query, e.Vector)))
            .Where(x => x.Similarity >= settings.MinSimilarity && x.Similarity > 0)
            .OrderByDescending(x => x.Similarity)
            .ThenByDescending(x => x.Entry.At)
            .Take(settings.K);

        double s = 0, f = 0;
        foreach (var (entry, similarity) in nearest)
        {
            if (entry.Success)
                s += similarity;
            else
                f += similarity;
        }

        var total = s + f;
        if (total > settings.MaxWeight)
        {
            var scale = settings.MaxWeight / total;
            s *= scale;
            f *= scale;
        }

        return (s, f);
    }

    private void Add(Entry entry)
    {
        var key = (entry.ArmId, entry.TaskKind);
        if (!_byArm.TryGetValue(key, out var list))
            _byArm[key] = list = [];
        list.Add(entry);
        Count++;
    }
}
