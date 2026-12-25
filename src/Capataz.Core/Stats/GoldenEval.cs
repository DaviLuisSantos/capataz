using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Stats;

/// <summary>
/// How the job of one golden task went. <see cref="RepeatedCalls"/> and <see cref="RepeatedErrors"/> are the times the
/// most repeated call and error of a worker came back after the first; with <see cref="ToolCalls"/> zero (no log) they
/// say nothing. <see cref="Score"/> goes from 0 to 100.
/// </summary>
public sealed record GoldenTrajectory(
    string Task, string? JobId, bool Approved, int ToolCalls, int RepeatedCalls, int RepeatedErrors, decimal? CostUsd, double Score);

/// <summary>
/// A golden run against the one before it. With a <see cref="Baseline"/>, <see cref="Score"/> and
/// <see cref="BaselineScore"/> are the means over the tasks the two runs have in common.
/// </summary>
public sealed record GoldenEvalReport(
    string? Run, string? Baseline, double? Score, double? BaselineScore, double? DropPoints, bool Regressed,
    IReadOnlyList<GoldenTrajectory> Tasks);

public interface IGoldenEval
{
    /// <summary>Scores <paramref name="run"/>, or the last run when null.</summary>
    Task<GoldenEvalReport> EvalAsync(string? run, CancellationToken ct);
}

/// <summary>
/// One ended task of a run, before scoring: the trajectory of each of its workers (empty when a log is missing) and the
/// cost of the job (null when unknown).
/// </summary>
public sealed record GoldenRunTask(
    string Task, string? JobId, bool Approved, IReadOnlyList<TrajectorySummary> Workers, decimal? CostUsd);

/// <summary>
/// Grades the trajectory of the golden runs, not only their outcome: the worker logs are replayed, so a run that still
/// approves but takes more steps, repeats itself or costs more than the run before shows up as a drop.
/// </summary>
public sealed class GoldenEval(IEventStore store, DataPaths paths, IOptions<CapatazOptions> options) : IGoldenEval
{
    private const double OutcomeWeight = 60;
    private const double StepsWeight = 20;
    private const double RepeatWeight = 10;
    private const double CostWeight = 10;

    public async Task<GoldenEvalReport> EvalAsync(string? run, CancellationToken ct)
    {
        var cells = await PairedReportService.CellsAsync(store,
            s => s.StartsWith(GoldenService.RunPrefix, StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);
        var runs = cells.GroupBy(c => c.Set, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Run: g.Key, Cells: g.Select(c => c.Cell).Where(c => c.Void is null && c.Success is not null)
                .GroupBy(c => c.Task, StringComparer.Ordinal)
                .ToDictionary(t => t.Key, t => t.Last(), StringComparer.Ordinal)))
            .ToList();
        var at = run is null ? runs.Count - 1 : runs.FindIndex(r => string.Equals(r.Run, run, StringComparison.OrdinalIgnoreCase));
        if (at < 0)
            return new GoldenEvalReport(run, null, null, null, null, false, []);

        var current = runs[at];
        var previous = runs.Take(at).LastOrDefault(r => r.Cells.Keys.Any(current.Cells.ContainsKey));
        var tasks = await LoadAsync(current.Cells.Values, ct).ConfigureAwait(false);
        var before = previous.Cells is null
            ? []
            : await LoadAsync(previous.Cells.Values.Where(c => current.Cells.ContainsKey(c.Task)), ct).ConfigureAwait(false);
        return Build(current.Run, previous.Run, tasks, before, options.Value.Golden.AlertDropPoints);
    }

    /// <summary>The report of <paramref name="tasks"/> against those of the baseline run.</summary>
    public static GoldenEvalReport Build(string? run, string? baseline, IReadOnlyList<GoldenRunTask> tasks,
        IReadOnlyList<GoldenRunTask> baselineTasks, double alertDropPoints)
    {
        var before = baselineTasks.ToDictionary(t => t.Task, StringComparer.Ordinal);
        var scored = tasks.OrderBy(t => t.Task, StringComparer.Ordinal)
            .Select(t => Grade(t, before.GetValueOrDefault(t.Task)))
            .ToList();
        var common = scored.Where(t => before.ContainsKey(t.Task)).ToList();
        if (common.Count == 0)
            return new GoldenEvalReport(run, baseline, scored.Count == 0 ? null : scored.Average(t => t.Score), null, null, false, scored);

        var score = common.Average(t => t.Score);
        // Each run is graded against the other, so a task that got better makes up for one that got worse.
        var now = tasks.ToDictionary(t => t.Task, StringComparer.Ordinal);
        var baselineScore = common.Average(t => Grade(before[t.Task], now[t.Task]).Score);
        var drop = baselineScore - score;
        return new GoldenEvalReport(run, baseline, score, baselineScore, drop, drop > alertDropPoints + 1e-9, scored);
    }

    /// <summary>
    /// 60 for the approval, 20 for the steps (calls of the other run over its own), 10 for not repeating a call or error
    /// (half with one repetition, a third with two...) and 10 for the cost against the other run, the ratios capped at 1.
    /// Without another run the two ratios count in full; a component that lacks its log or cost is left out and the others
    /// are scaled back to 100.
    /// </summary>
    private static GoldenTrajectory Grade(GoldenRunTask task, GoldenRunTask? other)
    {
        var (calls, repeatedCalls, repeatedErrors) = Steps(task);
        var points = task.Approved ? OutcomeWeight : 0;
        var total = OutcomeWeight;
        void Add(double weight, double? share)
        {
            if (share is not { } s)
                return;
            points += weight * s;
            total += weight;
        }

        double? steps = null;
        if (calls > 0)
        {
            var baseCalls = other is null ? calls : Steps(other).Calls;
            if (baseCalls > 0)
                steps = Math.Min(1, (double)baseCalls / calls);
        }
        Add(StepsWeight, steps);
        Add(RepeatWeight, calls == 0 ? null : 1.0 / (1 + Math.Max(repeatedCalls, repeatedErrors)));

        double? cost = null;
        if (task.CostUsd is { } now && now > 0)
        {
            var then = other is null ? now : other.CostUsd;
            if (then > 0)
                cost = Math.Min(1, (double)(then.Value / now));
        }
        Add(CostWeight, cost);

        return new GoldenTrajectory(task.Task, task.JobId, task.Approved, calls, repeatedCalls, repeatedErrors, task.CostUsd,
            points * 100 / total);
    }

    private static (int Calls, int RepeatedCalls, int RepeatedErrors) Steps(GoldenRunTask task) =>
        task.Workers.Count == 0
            ? (0, 0, 0)
            : (task.Workers.Sum(w => w.ToolCalls),
                task.Workers.Max(w => Math.Max(0, w.MaxRepeatedCall - 1)),
                task.Workers.Max(w => Math.Max(0, w.MaxRepeatedError - 1)));

    private async Task<IReadOnlyList<GoldenRunTask>> LoadAsync(IEnumerable<PairedCell> cells, CancellationToken ct)
    {
        var tasks = new List<GoldenRunTask>();
        foreach (var cell in cells)
        {
            var events = await store.ReadJobAsync(cell.JobId, ct: ct).ConfigureAwait(false);
            var logs = events.Where(e => e.Type == EventTypes.WorkerStarted)
                .Select(e => e.TaskId).Distinct(StringComparer.Ordinal)
                .Select(paths.WorkerLog)
                .ToList();
            // A missing log would understate the calls of the job, so it counts as no log at all.
            var workers = logs.All(File.Exists)
                ? logs.Select(l => TrajectoryShadow.Replay(TrajectoryShadow.ReadLines(l), options.Value.Trajectory, readOnly: false)).ToList()
                : [];
            tasks.Add(new GoldenRunTask(cell.Task, cell.JobId, cell.Success == true, workers,
                cell.CostUsd > 0 ? (decimal)cell.CostUsd : null));
        }
        return tasks;
    }
}
