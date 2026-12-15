namespace Capataz.Core.Stats;

/// <summary>An arm is a worker, or a worker with one of its models.</summary>
public static class ArmIds
{
    /// <summary>"dsh", "antigravity:gemini-4" (lower case).</summary>
    public static string Of(string worker, string? model) =>
        (string.IsNullOrWhiteSpace(model) ? worker : $"{worker}:{model}").ToLowerInvariant();

    /// <summary>Splits at the first ':', so a model may contain one.</summary>
    public static (string Worker, string? Model) Parse(string armId)
    {
        var at = armId.IndexOf(':');
        if (at < 0)
            return (armId, null);
        var model = armId[(at + 1)..];
        return (armId[..at], model.Length == 0 ? null : model);
    }
}

/// <summary>
/// One past run of an arm. TaskKind: "question" | "change". Prompt: the text the run was given, when known (read by the
/// bandit's kNN prior). Effort: the one the run was started with, when known; it is not part of the arm.
/// </summary>
public sealed record ArmObservation(string ArmId, string Worker, string? Model, string TaskKind, string RepoKey,
    bool Success, decimal? CostUsd, long DurationMs, DateTimeOffset At, string? Prompt = null,
    string? Effort = null);

public interface IArmStatsSource
{
    Task<IReadOnlyList<ArmObservation>> ObservationsAsync(DateTimeOffset since, CancellationToken ct);
}

/// <summary>
/// Successes and failures per arm, weighted by age (2^(-days/H)), in the scopes "global", "kind:{k}" and
/// "repo:{r}|kind:{k}". The runs with a known effort are also counted per effort, apart from the counts of the arm.
/// </summary>
public sealed class ScopedArmStats
{
    private sealed class Totals
    {
        public double CostWeight, Cost, DurationWeight, DurationSec;
    }

    private readonly Dictionary<(string Arm, string Scope), (double S, double F)> _counts = [];
    private readonly Dictionary<(string Arm, string Scope), Dictionary<string, (double S, double F)>> _efforts = [];
    private readonly Dictionary<string, Totals> _totals = new(StringComparer.Ordinal);

    private ScopedArmStats() { }

    public static ScopedArmStats Build(IEnumerable<ArmObservation> obs, DateTimeOffset now, double halfLifeDays)
    {
        var stats = new ScopedArmStats();
        foreach (var o in obs)
        {
            var weight = ArmStatistics.Decay(now - o.At, halfLifeDays);
            var arm = Normalize(o.ArmId);
            // A throwaway repository (bench, e2e) says nothing about the others.
            string[] scopes = ArmStatistics.IsTempRepo(o.RepoKey)
                ? [$"repo:{o.RepoKey}|kind:{o.TaskKind}"]
                : ["global", $"kind:{o.TaskKind}", $"repo:{o.RepoKey}|kind:{o.TaskKind}"];
            foreach (var scope in scopes)
            {
                var key = (arm, Normalize(scope));
                var (s, f) = stats._counts.GetValueOrDefault(key);
                stats._counts[key] = o.Success ? (s + weight, f) : (s, f + weight);

                if (string.IsNullOrWhiteSpace(o.Effort))
                    continue;
                if (!stats._efforts.TryGetValue(key, out var efforts))
                    stats._efforts[key] = efforts = new(StringComparer.Ordinal);
                var effort = Normalize(o.Effort.Trim());
                var (es, ef) = efforts.GetValueOrDefault(effort);
                efforts[effort] = o.Success ? (es + weight, ef) : (es, ef + weight);
            }

            if (!stats._totals.TryGetValue(arm, out var totals))
                stats._totals[arm] = totals = new Totals();
            totals.DurationWeight += weight;
            totals.DurationSec += weight * o.DurationMs / 1000.0;
            if (o.CostUsd is { } cost)
            {
                totals.CostWeight += weight;
                totals.Cost += weight * (double)cost;
            }
        }

        return stats;
    }

    /// <summary>
    /// (0, 0) for an arm or scope never observed. A "worker:model" arm without a run of its own in the scope reads the
    /// runs of the worker whose model was not recorded, so a model new to the log does not start from the prior alone.
    /// </summary>
    public (double S, double F) Get(string armId, string scope)
    {
        var arm = Normalize(armId);
        var key = Normalize(scope);
        if (_counts.TryGetValue((arm, key), out var own))
            return own;
        return Fallback(arm) is { } worker ? _counts.GetValueOrDefault((worker, key)) : default;
    }

    /// <summary>
    /// The counts of one effort (any case) of the arm; (0, 0) when it never ran with it. Reads the runs of the same arm as
    /// <see cref="Get"/>: the worker's own only when the arm has none in the scope.
    /// </summary>
    public (double S, double F) GetEffort(string armId, string effort, string scope)
    {
        var arm = Normalize(armId);
        var key = Normalize(scope);
        var source = _counts.ContainsKey((arm, key)) ? arm : Fallback(arm) ?? arm;
        return _efforts.TryGetValue((source, key), out var efforts) ? efforts.GetValueOrDefault(Normalize(effort)) : default;
    }

    /// <summary>Weighted mean over the runs that report a cost; 0 without any. Falls back like <see cref="Get"/>.</summary>
    public double MeanCostUsd(string armId) =>
        TotalsOf(armId) is { CostWeight: > 0 } t ? t.Cost / t.CostWeight : 0;

    public double MeanDurationSec(string armId) =>
        TotalsOf(armId) is { DurationWeight: > 0 } t ? t.DurationSec / t.DurationWeight : 0;

    private Totals? TotalsOf(string armId)
    {
        var arm = Normalize(armId);
        if (_totals.TryGetValue(arm, out var own))
            return own;
        return Fallback(arm) is { } worker && _totals.TryGetValue(worker, out var shared) ? shared : null;
    }

    /// <summary>The bare worker of a "worker:model" arm; null for an arm that already is one.</summary>
    private static string? Fallback(string arm)
    {
        var (worker, model) = ArmIds.Parse(arm);
        return model is null ? null : worker;
    }

    private static string Normalize(string value) => value.ToLowerInvariant();
}

public static class ArmStatistics
{
    /// <summary>Weight of an observation of this age; a future one weighs 1, and a half-life of 0 or less means no decay.</summary>
    public static double Decay(TimeSpan age, double halfLifeDays) =>
        halfLifeDays <= 0 ? 1 : Math.Pow(2, -Math.Max(0, age.TotalDays) / halfLifeDays);

    /// <summary>Wilson score interval; (0, 1) without observations. Accepts weighted (fractional) counts.</summary>
    public static (double Low, double High) Wilson(double successes, double n, double z = 1.96)
    {
        if (n <= 0)
            return (0, 1);

        var p = Math.Clamp(successes / n, 0, 1);
        var z2 = z * z;
        var denominator = 1 + z2 / n;
        var center = (p + z2 / (2 * n)) / denominator;
        var half = z * Math.Sqrt(p * (1 - p) / n + z2 / (4 * n * n)) / denominator;
        return (Math.Clamp(center - half, 0, 1), Math.Clamp(center + half, 0, 1));
    }

    /// <summary>True for a repository key under the system's temporary folder.</summary>
    public static bool IsTempRepo(string repoKey)
    {
        if (string.IsNullOrWhiteSpace(repoKey) || !Path.IsPathFullyQualified(repoKey))
            return false;
        var temp = RepoKey(Path.GetTempPath());
        return temp.Length > 0 && repoKey.StartsWith(temp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Full path, lower case, without a trailing separator.</summary>
    public static string RepoKey(string repoPath) =>
        string.IsNullOrWhiteSpace(repoPath)
            ? ""
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoPath)).ToLowerInvariant();
}
