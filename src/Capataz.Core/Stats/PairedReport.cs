using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;

namespace Capataz.Core.Stats;

/// <summary>One way of running a task: a worker (with its model and effort), directly or through the lead.</summary>
public sealed record PairedArmSpec(string Name, string Worker, string? Model = null, string? Effort = null, bool SkipPlan = true, string? Swarm = null);

/// <summary>A request and the commit it is made on, so every arm starts from the same code.</summary>
public sealed record PairedTaskSpec(string Id, string Repo, string BaseRef, string Prompt, string? TestCommand = null,
    string? BuildCommand = null);

/// <summary>A paired set: every task is run once in every arm.</summary>
public sealed record PairedSet(string Name, IReadOnlyList<PairedArmSpec> Arms, IReadOnlyList<PairedTaskSpec> Tasks);

public sealed record PairedArmResult(string Arm, int N, int Successes, double Rate, double WilsonLow, double WilsonHigh,
    double MeanCostUsd, double MedianSeconds, int Unverified);

/// <summary>A − B over the tasks that ended in both arms, with paired bootstrap 95% intervals.</summary>
public sealed record PairedDifference(string A, string B, int Tasks, double RateDiff, double RateLow, double RateHigh,
    double CostDiffUsd, double CostLow, double CostHigh, double SecondsDiff, double SecondsLow, double SecondsHigh);

/// <summary>
/// The outcome of one task in one arm; Success is null while its job has not ended. <see cref="Void"/> is set when the
/// job ended for a reason that says nothing about the task (no credit, cancelled, interrupted): it counts in no rate
/// and the pair is run again.
/// </summary>
public sealed record PairedCell(string Task, string Arm, string JobId, bool? Success, double CostUsd, double Seconds,
    string? Void = null);

/// <summary>
/// The oracle solves a task when any arm did; the gap is how far the best single arm is from it, over the tasks that
/// ended in every arm. A small gap means no selector can gain much over always using that arm.
/// </summary>
public sealed record PairedReport(string Set, int Tasks, int Pending, int CompleteTasks, string? BestArm, double BestRate,
    double OracleRate, double Gap, double GapLow, double GapHigh, IReadOnlyList<PairedArmResult> Arms,
    IReadOnlyList<PairedDifference> Differences, IReadOnlyList<PairedCell> Cells, int Voided = 0);

public interface IPairedReportService
{
    Task<PairedReport> GetAsync(string set, CancellationToken ct);

    Task<PairedSet> CandidatesAsync(string name, CancellationToken ct);
}

public sealed class PairedReportService(
    IEventStore store,
    IWorkerCatalog catalog,
    IWorkerHealth health) : IPairedReportService
{
    public const int Resamples = 2000;

    public async Task<PairedReport> GetAsync(string set, CancellationToken ct)
    {
        var cells = await CellsAsync(store, s => string.Equals(s, set, StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);
        return Build(set, cells.Select(c => c.Cell).ToList(),
            cells.Where(c => c.Unverified).Select(c => (c.Cell.Task, c.Cell.Arm)).ToHashSet());
    }

    /// <summary>
    /// The cells of every paired set whose name <paramref name="sets"/> accepts: one per set, task and arm (a pair run
    /// again keeps the run that says most, see <see cref="Weight"/>).
    /// </summary>
    public static async Task<IReadOnlyList<(string Set, PairedCell Cell, bool Unverified)>> CellsAsync(
        IEventStore store, Func<string, bool> sets, CancellationToken ct)
    {
        var created = await store.ReadByTypesAsync([JobEventTypes.JobCreated], DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct)
            .ConfigureAwait(false);
        var accepted = await store.ReadByTypesAsync([JobEventTypes.JobAccepted], DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct)
            .ConfigureAwait(false);
        // A job still waiting or preparing has only its request.
        var runs = created.Select(e => (e.TaskId, e.GetPayload<JobCreated>().Paired))
            .Concat(accepted.Select(e => (e.TaskId, e.GetPayload<JobAccepted>().Request.Paired)))
            .Where(x => x.Paired is { } p && sets(p.Set))
            .GroupBy(x => x.TaskId, StringComparer.Ordinal)
            .Select(g => (JobId: g.Key, Paired: g.First().Paired!))
            .ToList();

        var cells = new Dictionary<(string Set, string Task, string Arm), (string Set, PairedCell Cell, bool Unverified)>();
        foreach (var (jobId, paired) in runs.OrderBy(r => r.JobId, StringComparer.Ordinal))
        {
            var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
            var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
            // The wait of a deferred job is not time the arm took.
            var waited = events.LastOrDefault(e => e.Type == JobEventTypes.JobAdmitted) is { } admitted
                ? (admitted.OccurredAt - events[0].OccurredAt).TotalSeconds : 0;
            var cell = new PairedCell(paired.Task, paired.Arm, jobId,
                state.IsTerminal ? state.Status == JobStatus.Completed : null,
                (double)state.EstimatedCostUsd, Math.Max(0, state.DurationMs / 1000.0 - waited), VoidOf(state));
            var key = (paired.Set.ToUpperInvariant(), paired.Task, paired.Arm);
            // A pair run again: a run that counts is never hidden by one that does not, nor one that ended by one
            // still going; between equals the last one stays.
            if (!cells.TryGetValue(key, out var old) || Weight(cell) >= Weight(old.Cell))
                cells[key] = (paired.Set, cell, state.Unverified);
        }

        return cells.Values.ToList();
    }

    private static int Weight(PairedCell cell) => cell.Void is not null ? 0 : cell.Success is null ? 1 : 2;

    /// <summary>Why the end of a job says nothing about its task; null when it does (or the job has not ended).</summary>
    public static string? VoidOf(JobState state) =>
        !state.IsTerminal || state.Status == JobStatus.Completed ? null
        : state.Status == JobStatus.Cancelled ? "cancelled"
        : state.FailureKind == WorkerFailures.OutOfCredit ? WorkerFailures.OutOfCredit
        : state.Reason?.StartsWith("interrupted", StringComparison.Ordinal) == true ? "interrupted"
        : null;

    /// <summary>The report of a set from its cells (one per task and arm).</summary>
    public static PairedReport Build(string set, IReadOnlyList<PairedCell> cells,
        IReadOnlySet<(string Task, string Arm)>? unverified = null, int seed = 12345)
    {
        var voided = cells.Count(c => c.Void is not null);
        cells = cells.Where(c => c.Void is null).ToList();
        var all = cells;
        var ended = cells.Where(c => c.Success is not null).ToList();
        var arms = cells.Select(c => c.Arm).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var byTask = ended.GroupBy(c => c.Task, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToDictionary(c => c.Arm, StringComparer.Ordinal), StringComparer.Ordinal);

        var results = arms.Select(arm =>
        {
            var own = ended.Where(c => c.Arm == arm).ToList();
            var n = own.Count;
            var successes = own.Count(c => c.Success == true);
            var (low, high) = n == 0 ? (0d, 1d) : ArmStatistics.Wilson(successes, n);
            return new PairedArmResult(arm, n, successes, n == 0 ? 0 : (double)successes / n, low, high,
                n == 0 ? 0 : own.Average(c => c.CostUsd), Median(own.Select(c => c.Seconds)),
                own.Count(c => unverified?.Contains((c.Task, c.Arm)) == true));
        }).ToList();

        var differences = new List<PairedDifference>();
        for (var i = 0; i < arms.Count; i++)
        {
            for (var j = i + 1; j < arms.Count; j++)
            {
                var (a, b) = (arms[i], arms[j]);
                var both = byTask.Values.Where(t => t.ContainsKey(a) && t.ContainsKey(b)).ToList();
                if (both.Count == 0)
                    continue;
                var rate = Bootstrap(both, s => s.Average(t => Hit(t[a]) - Hit(t[b])), seed);
                var cost = Bootstrap(both, s => s.Average(t => t[a].CostUsd - t[b].CostUsd), seed);
                var seconds = Bootstrap(both, s => s.Average(t => t[a].Seconds - t[b].Seconds), seed);
                differences.Add(new PairedDifference(a, b, both.Count, rate.Value, rate.Low, rate.High,
                    cost.Value, cost.Low, cost.High, seconds.Value, seconds.Low, seconds.High));
            }
        }

        // The gap is only fair over the tasks every arm had a go at.
        var complete = byTask.Values.Where(t => arms.All(t.ContainsKey)).ToList();
        string? bestArm = null;
        double bestRate = 0, oracleRate = 0;
        (double Value, double Low, double High) gap = (0, 0, 0);
        if (complete.Count > 0 && arms.Count > 0)
        {
            double RateOf(IReadOnlyList<Dictionary<string, PairedCell>> s, string arm) => s.Average(t => Hit(t[arm]));
            double Oracle(IReadOnlyList<Dictionary<string, PairedCell>> s) => s.Average(t => arms.Any(a => t[a].Success == true) ? 1d : 0d);
            bestArm = arms.MaxBy(a => RateOf(complete, a))!;
            bestRate = RateOf(complete, bestArm);
            oracleRate = Oracle(complete);
            // The best arm is chosen again in each resample, as it would be on new tasks.
            gap = Bootstrap(complete, s => Oracle(s) - arms.Max(a => RateOf(s, a)), seed);
        }

        return new PairedReport(set, cells.Select(c => c.Task).Distinct(StringComparer.Ordinal).Count(),
            cells.Count(c => c.Success is null), complete.Count, bestArm, bestRate, oracleRate, gap.Value, gap.Low, gap.High,
            results, differences,
            all.OrderBy(c => c.Task, StringComparer.Ordinal).ThenBy(c => c.Arm, StringComparer.Ordinal).ToList(), voided);
    }

    private static double Hit(PairedCell cell) => cell.Success == true ? 1 : 0;

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count == 0 ? 0
            : sorted.Count % 2 == 1 ? sorted[sorted.Count / 2]
            : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
    }

    /// <summary>The statistic over the tasks and its percentile interval over resamples of the tasks, with replacement.</summary>
    private static (double Value, double Low, double High) Bootstrap<T>(
        IReadOnlyList<T> tasks, Func<IReadOnlyList<T>, double> statistic, int seed)
    {
        var value = statistic(tasks);
        if (tasks.Count < 2)
            return (value, value, value);
        var rng = new Random(seed);
        var draws = new double[Resamples];
        var sample = new T[tasks.Count];
        for (var r = 0; r < Resamples; r++)
        {
            for (var i = 0; i < sample.Length; i++)
                sample[i] = tasks[rng.Next(tasks.Count)];
            draws[r] = statistic(sample);
        }

        Array.Sort(draws);
        return (value, draws[(int)(0.025 * (Resamples - 1))], draws[(int)Math.Ceiling(0.975 * (Resamples - 1))]);
    }

    /// <summary>
    /// A set made from the past: every tested change that was a request of its own (not a question, a plan, a race, a
    /// continuation, an escalation or a paired run), once per repository and prompt, on the commit it was made on. The
    /// arms are the workers that can be part of a plan, each running directly.
    /// </summary>
    public async Task<PairedSet> CandidatesAsync(string name, CancellationToken ct)
    {
        var created = await store.ReadByTypesAsync([JobEventTypes.JobCreated], DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct)
            .ConfigureAwait(false);
        var seen = new HashSet<(string, string)>();
        var tasks = new List<PairedTaskSpec>();
        foreach (var e in created)
        {
            var job = e.GetPayload<JobCreated>();
            if (job.Question || job.PlanOnly || job.Race is not null || job.ContinuesFrom is not null
                || job.EscalatedFrom is not null || job.Paired is not null || string.IsNullOrWhiteSpace(job.TestCommand)
                || string.IsNullOrWhiteSpace(job.BaseCommit) || ArmStatistics.IsTempRepo(ArmStatistics.RepoKey(job.RepoPath))
                || !Directory.Exists(job.RepoPath)
                // An old job may have run a question as a change: what reads as a question is no task to compare.
                || RuleAdvisor.Suggest(new AdvisorInput(job.Prompt, null, [], RouteSignals.Empty)).Exit == "answer"
                || !seen.Add((job.RepoPath.ToUpperInvariant(), job.Prompt.Trim())))
                continue;
            tasks.Add(new PairedTaskSpec($"t{tasks.Count + 1:00}", job.RepoPath, job.BaseCommit, job.Prompt, job.TestCommand,
                job.BuildCommand));
        }

        // A worker that is out now (no credit, open circuit) is no arm: its runs could only fail.
        var arms = catalog.All.Where(w => !w.Direct && health?.IsAvailable(w.Name) != false)
            .Select(w => new PairedArmSpec(w.Name, w.Name)).ToList();
        return new PairedSet(name, arms, tasks);
    }
}
