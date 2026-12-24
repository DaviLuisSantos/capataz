using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Stats;

/// <summary>
/// One task of the golden set: a real request on the commit it was made on. It is accepted when its job ends approved,
/// that is when <see cref="AcceptanceCommand"/> (the test command, then the optional <see cref="CheckCommand"/>) passes
/// on the result. <see cref="SourceJob"/> is the job of the history it came from. <see cref="Workers"/> pins the allowed
/// workers; left empty (the default) the router decides, as it would for the request today.
/// </summary>
public sealed record GoldenTask(
    string Id, string Repo, string BaseRef, string Prompt, string? TestCommand, string? BuildCommand = null,
    string? CheckCommand = null, string? SourceJob = null, string? Acceptance = null, IReadOnlyList<string>? Workers = null)
{
    public string? AcceptanceCommand =>
        string.IsNullOrWhiteSpace(CheckCommand) ? NullIfBlank(TestCommand)
        : string.IsNullOrWhiteSpace(TestCommand) ? CheckCommand.Trim()
        : $"{TestCommand.Trim()} && {CheckCommand.Trim()}";

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

public sealed record GoldenSet(IReadOnlyList<GoldenTask> Tasks, DateTimeOffset? CreatedAt = null);

/// <summary>What <c>golden init</c> wrote, and where.</summary>
public sealed record GoldenInitResult(string Path, GoldenSet Set);

/// <summary>One run of the set: its jobs that ended (not voided), approved, still going and voided.</summary>
public sealed record GoldenRun(string Run, int Tasks, int Ended, int Approved, int Pending, int Voided, double Rate);

/// <summary>
/// A task in the last two runs. <see cref="Change"/>: regressed, fixed, passed, failed, new (not in the previous run),
/// missing (not in the last run) or pending (no end in one of them).
/// </summary>
public sealed record GoldenTaskResult(string Task, bool? Previous, bool? Current, string Change, string? JobId);

/// <summary>
/// The last run against the one before it. The rates compared are over the <see cref="Common"/> tasks that ended in
/// both, so a run still going or a voided job never reads as a drop; <see cref="Alert"/> is set when the approval fell
/// by more than <see cref="AlertDropPoints"/> points.
/// </summary>
public sealed record GoldenReport(
    GoldenRun? Current, GoldenRun? Previous, int Common, double? CurrentRate, double? PreviousRate, double? DropPoints,
    double AlertDropPoints, bool Alert, IReadOnlyList<GoldenTaskResult> Tasks, IReadOnlyList<GoldenRun> Runs);

public interface IGoldenService
{
    /// <summary>The file of the set: <c>golden.json</c> in the data directory.</summary>
    string FilePath { get; }

    GoldenSet? Load();

    Task<GoldenSet> CandidatesAsync(int limit, CancellationToken ct);

    /// <summary>Writes the candidates to the file; null when it exists and <paramref name="force"/> is false.</summary>
    Task<GoldenInitResult?> InitAsync(int limit, bool force, CancellationToken ct);

    Task<GoldenReport> ReportAsync(CancellationToken ct);
}

/// <summary>
/// The golden set: real approved requests, run now and then (as paired runs named <c>golden-…</c>, so they are never
/// merged and stay out of the advisor report) to see whether a change of model, prompt or routing lowered approval.
/// </summary>
public sealed class GoldenService(IEventStore store, DataPaths paths, IOptions<CapatazOptions> options) : IGoldenService
{
    public const string RunPrefix = "golden-";
    public const string Arm = "golden";
    public const int DefaultCandidates = 50;
    public const string DefaultAcceptance = "o comando de teste do job passa no resultado";

    public string FilePath => Path.Combine(paths.Root, "golden.json");

    /// <summary>The name of a new run: sortable, so the last run is the greatest name.</summary>
    public static string RunName(DateTimeOffset at) => RunPrefix + at.UtcDateTime.ToString("yyyyMMdd-HHmmss-fff");

    public GoldenSet? Load() =>
        File.Exists(FilePath)
            ? JsonSerializer.Deserialize<GoldenSet>(File.ReadAllText(FilePath), CapatazJson.Options)
            : null;

    public async Task<GoldenInitResult?> InitAsync(int limit, bool force, CancellationToken ct)
    {
        if (File.Exists(FilePath) && !force)
            return null;
        var set = await CandidatesAsync(limit, ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(FilePath,
            JsonSerializer.Serialize(set, new JsonSerializerOptions(CapatazJson.Options) { WriteIndented = true }), ct)
            .ConfigureAwait(false);
        return new GoldenInitResult(FilePath, set);
    }

    /// <summary>
    /// Candidates from the history: changes that ended approved (and were not later reviewed as wrong), with a test
    /// command and the commit they were made on, a request of their own (not a question, a plan, a race, a duel, a
    /// continuation or a paired run), in a repository that still exists, once per repository and request. Those a
    /// person reviewed as correct come first, then the merged ones, each group newest first; at most
    /// <paramref name="limit"/>.
    /// </summary>
    public async Task<GoldenSet> CandidatesAsync(int limit, CancellationToken ct)
    {
        var all = DateTimeOffset.MinValue;
        var end = DateTimeOffset.MaxValue;
        var created = await store.ReadByTypesAsync([JobEventTypes.JobCreated], all, end, ct).ConfigureAwait(false);
        var completed = (await store.ReadByTypesAsync([JobEventTypes.JobCompleted], all, end, ct).ConfigureAwait(false))
            .Where(e => e.GetPayload<JobCompleted>().Missing is not { Count: > 0 })
            .Select(e => e.TaskId).ToHashSet(StringComparer.Ordinal);
        var merged = (await store.ReadByTypesAsync([JobEventTypes.JobMerged], all, end, ct).ConfigureAwait(false))
            .Select(e => e.TaskId).ToHashSet(StringComparer.Ordinal);
        var verdicts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in await store.ReadByTypesAsync([JobEventTypes.JobReviewed], all, end, ct).ConfigureAwait(false))
            verdicts[e.TaskId] = e.GetPayload<JobReviewed>().Verdict;

        var candidates = new List<(GoldenTask Task, int Rank, DateTimeOffset At)>();
        var seen = new HashSet<(string, string)>();
        foreach (var e in created.OrderByDescending(e => e.OccurredAt))
        {
            var job = e.GetPayload<JobCreated>();
            var verdict = verdicts.GetValueOrDefault(e.TaskId);
            if (!completed.Contains(e.TaskId) || verdict == ReviewVerdicts.Wrong
                || job.Question || job.PlanOnly || job.Race is not null || job.Duel || job.ContinuesFrom is not null
                || job.Paired is not null || string.IsNullOrWhiteSpace(job.TestCommand) || string.IsNullOrWhiteSpace(job.BaseCommit)
                || ArmStatistics.IsTempRepo(ArmStatistics.RepoKey(job.RepoPath)) || !Directory.Exists(job.RepoPath)
                || RuleAdvisor.Suggest(new AdvisorInput(job.Prompt, null, [], RouteSignals.Empty)).Exit == "answer"
                || !seen.Add((job.RepoPath.ToUpperInvariant(), job.Prompt.Trim())))
                continue;
            var rank = verdict == ReviewVerdicts.Correct ? 2 : merged.Contains(e.TaskId) ? 1 : 0;
            candidates.Add((new GoldenTask("", job.RepoPath, job.BaseCommit, job.Prompt, job.TestCommand, job.BuildCommand,
                SourceJob: e.TaskId, Acceptance: DefaultAcceptance), rank, e.OccurredAt));
        }

        var chosen = candidates.OrderByDescending(c => c.Rank).ThenByDescending(c => c.At).Take(Math.Max(0, limit))
            .Select((c, i) => c.Task with { Id = $"g{i + 1:00}" })
            .ToList();
        return new GoldenSet(chosen, DateTimeOffset.UtcNow);
    }

    public async Task<GoldenReport> ReportAsync(CancellationToken ct)
    {
        var cells = await PairedReportService.CellsAsync(store,
            s => s.StartsWith(RunPrefix, StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);
        return Build(cells.Select(c => (c.Set, c.Cell)).ToList(), options.Value.Golden.AlertDropPoints);
    }

    /// <summary>The report from the cells of every run (one per run and task).</summary>
    public static GoldenReport Build(IReadOnlyList<(string Run, PairedCell Cell)> cells, double alertDropPoints)
    {
        var byRun = cells.GroupBy(c => c.Run, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Run: g.Key, Cells: g.Select(c => c.Cell).GroupBy(c => c.Task, StringComparer.Ordinal)
                .ToDictionary(t => t.Key, t => t.Last(), StringComparer.Ordinal)))
            .ToList();
        var runs = byRun.Select(r => Summary(r.Run, r.Cells.Values.ToList())).ToList();
        if (byRun.Count == 0)
            return new GoldenReport(null, null, 0, null, null, null, alertDropPoints, false, [], runs);

        var current = byRun[^1].Cells;
        var previous = byRun.Count > 1 ? byRun[^2].Cells : null;
        static bool? Outcome(PairedCell? c) => c is null || c.Void is not null ? null : c.Success;

        var tasks = new List<GoldenTaskResult>();
        int common = 0, currentApproved = 0, previousApproved = 0;
        foreach (var task in current.Keys.Union(previous?.Keys ?? Enumerable.Empty<string>(), StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var cur = current.GetValueOrDefault(task);
            var prev = previous?.GetValueOrDefault(task);
            var (c, p) = (Outcome(cur), Outcome(prev));
            var change = cur is null ? "missing"
                : prev is null ? "new"
                : c is null || p is null ? "pending"
                : (p.Value, c.Value) switch
                {
                    (true, false) => "regressed",
                    (false, true) => "fixed",
                    (true, true) => "passed",
                    _ => "failed",
                };
            if (c is not null && p is not null)
            {
                common++;
                if (c.Value) currentApproved++;
                if (p.Value) previousApproved++;
            }
            tasks.Add(new GoldenTaskResult(task, p, c, change, cur?.JobId ?? prev?.JobId));
        }

        double? currentRate = common == 0 ? null : (double)currentApproved / common;
        double? previousRate = common == 0 ? null : (double)previousApproved / common;
        double? drop = currentRate is { } cr && previousRate is { } pr ? (pr - cr) * 100 : null;
        return new GoldenReport(runs[^1], previous is null ? null : runs[^2], common, currentRate, previousRate, drop,
            alertDropPoints, drop > alertDropPoints + 1e-9, tasks, runs);
    }

    private static GoldenRun Summary(string run, IReadOnlyList<PairedCell> cells)
    {
        var counted = cells.Where(c => c.Void is null).ToList();
        var ended = counted.Count(c => c.Success is not null);
        var approved = counted.Count(c => c.Success == true);
        return new GoldenRun(run, cells.Count, ended, approved, counted.Count(c => c.Success is null), cells.Count - counted.Count,
            ended == 0 ? 0 : (double)approved / ended);
    }
}
