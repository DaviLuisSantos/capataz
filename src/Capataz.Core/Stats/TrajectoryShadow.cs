using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Stats;

/// <summary>A past run the trajectory rule fires on: at which tool call, and how the run really ended.</summary>
public sealed record TrajectoryFlag(string TaskId, string? JobId, string Worker, bool Succeeded, string Rule, int RuleAt, int ToolCalls);

/// <summary>
/// How the trajectory rule, with the configured thresholds, would have fired on the history (shadow mode): on runs that
/// failed (true positives, and the tool calls the cut would have saved) and on runs that succeeded (false positives).
/// Runs the rule really cancelled (<c>trajectory.escalated</c>) are counted apart: their failure was caused by the rule.
/// </summary>
public sealed record TrajectoryReport(
    bool EarlyEscalate,
    int MaxCallsWithoutFileChange,
    int MaxRepeatedCall,
    int MaxRepeatedError,
    int Runs,
    int Succeeded,
    int Failed,
    int FlaggedFailed,
    int FlaggedSucceeded,
    int CallsSaved,
    int Escalated,
    int WithoutTrajectory,
    IReadOnlyList<TrajectoryFlag> Flags);

/// <summary>One finished run with its trajectory, replayed from its worker log.</summary>
public sealed record ShadowRun(string TaskId, string? JobId, string Worker, bool Succeeded, TrajectorySummary Trajectory, bool Escalated = false);

public interface ITrajectoryShadow
{
    Task<TrajectoryReport> GetAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}

/// <summary>
/// Replays the worker log of every finished task of the period through <see cref="WorkerActivityParser"/> and
/// <see cref="TrajectoryTracker"/>, so the rule can be judged on runs recorded before the signals existed.
/// </summary>
public sealed class TrajectoryShadow(IEventStore store, DataPaths paths, IOptions<CapatazOptions> options) : ITrajectoryShadow
{
    public async Task<TrajectoryReport> GetAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var o = options.Value.Trajectory;
        var events = await store.ReadByTypesAsync(
            [EventTypes.TaskCreated, EventTypes.WorkerStarted, EventTypes.TaskCompleted, EventTypes.TaskFailed, EventTypes.TrajectoryEscalated],
            from, to, ct).ConfigureAwait(false);

        var runs = new List<ShadowRun>();
        var without = 0;
        foreach (var task in events.GroupBy(e => e.TaskId, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var started = task.LastOrDefault(e => e.Type == EventTypes.WorkerStarted);
            var end = task.LastOrDefault(e => e.Type is EventTypes.TaskCompleted or EventTypes.TaskFailed);
            if (started is null || end is null)
                continue;
            var created = task.FirstOrDefault(e => e.Type == EventTypes.TaskCreated);
            var readOnly = created is not null && WorkerPrompts.IsReadOnly(created.GetPayload<TaskCreated>().Prompt);
            var log = paths.WorkerLog(task.Key);
            if (!File.Exists(log))
            {
                without++;
                continue;
            }
            var summary = Replay(ReadLines(log), o, readOnly);
            if (summary.ToolCalls == 0)
            {
                without++;
                continue;
            }
            var succeeded = end.Type == EventTypes.TaskCompleted && end.GetPayload<TaskCompleted>().Approved;
            runs.Add(new ShadowRun(task.Key, end.JobId ?? started.JobId, started.GetPayload<WorkerStarted>().Worker, succeeded, summary,
                task.Any(e => e.Type == EventTypes.TrajectoryEscalated)));
        }
        return Build(runs, o, without);
    }

    /// <summary>The trajectory of one run from its stdout lines, with the rule in shadow mode.</summary>
    public static TrajectorySummary Replay(IEnumerable<string> lines, TrajectoryOptions options, bool readOnly)
    {
        var parser = new WorkerActivityParser();
        var tracker = new TrajectoryTracker(Shadow(options), readOnly);
        foreach (var line in lines)
        {
            if (parser.Feed(line) is { } activity)
                tracker.FeedActivity(activity);
            else
                tracker.FeedLine(line);
        }
        return tracker.Summary();
    }

    /// <summary>The confusion counts of the rule over finished runs.</summary>
    public static TrajectoryReport Build(IReadOnlyCollection<ShadowRun> runs, TrajectoryOptions options, int withoutTrajectory = 0)
    {
        var judged = runs.Where(r => !r.Escalated).ToList();
        var flags = judged
            .Where(r => r.Trajectory.Rule is not null && r.Trajectory.RuleAt is not null)
            .Select(r => new TrajectoryFlag(r.TaskId, r.JobId, r.Worker, r.Succeeded, r.Trajectory.Rule!, r.Trajectory.RuleAt!.Value, r.Trajectory.ToolCalls))
            .OrderBy(f => f.Succeeded).ThenBy(f => f.TaskId, StringComparer.Ordinal)
            .ToList();
        return new TrajectoryReport(
            options.EarlyEscalate, options.MaxCallsWithoutFileChange, options.MaxRepeatedCall, options.MaxRepeatedError,
            judged.Count,
            judged.Count(r => r.Succeeded),
            judged.Count(r => !r.Succeeded),
            flags.Count(f => !f.Succeeded),
            flags.Count(f => f.Succeeded),
            flags.Where(f => !f.Succeeded).Sum(f => Math.Max(0, f.ToolCalls - f.RuleAt)),
            runs.Count - judged.Count,
            withoutTrajectory,
            flags);
    }

    private static TrajectoryOptions Shadow(TrajectoryOptions o) => new()
    {
        EarlyEscalate = false,
        MaxCallsWithoutFileChange = o.MaxCallsWithoutFileChange,
        MaxRepeatedCall = o.MaxRepeatedCall,
        MaxRepeatedError = o.MaxRepeatedError,
    };

    /// <summary>The lines of a log that may still be written to.</summary>
    internal static IEnumerable<string> ReadLines(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
            yield return line;
    }
}
