using System.Globalization;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace Capataz.Core.Stats;

public sealed record FreeCallCounts(int Requests, int RateLimited, int TransportErrors, int Unconfirmed);
/// <param name="Role">What the calls were made for: <c>plan</c>, <c>worker</c>, <c>repair</c> or <c>review</c>; null when it was not recorded.</param>
public sealed record FreeCallTask(string TaskId, string Provider, string Model, FreeCallCounts Calls, string? Role = null);
public sealed record FreeCallJob(string JobId, DateTimeOffset Started, bool Economy, string Outcome,
    bool PartialCoverage, int Pauses, int Refused, IReadOnlyList<FreeCallTask> Tasks);
public sealed record FreeCallPeriod(DateTimeOffset From, DateTimeOffset To, int TrackedJobs, int UntrackedJobs,
    int Approved, int Failed, int Cancelled, int Pending, int PartialJobs, int Pauses, int Refused,
    int Requests, double? RequestsPerApprovedJob, double? ApprovalRate,
    IReadOnlyDictionary<string, FreeCallCounts> ByProvider, IReadOnlyDictionary<string, FreeCallCounts> ByRole);
public sealed record FreeCallReport(DateTimeOffset? TrackingSince, FreeCallPeriod Current, FreeCallPeriod Previous,
    double? SavingsPercent, IReadOnlyList<FreeCallJob> Jobs);

/// <summary>Follow a cohort from its first run through its latest outcome, including resumed attempts.</summary>
public static class FreeCallTelemetry
{
    /// <summary>The key in <see cref="FreeCallPeriod.ByRole"/> of the calls without a role, as those from before it was recorded.</summary>
    public const string UnknownRole = "unknown";

    public static void Start(string root, DateTimeOffset now) => Budget.FreeCallScope.InitializeTelemetry(root, now);

    private sealed class Entry(string id, DateTimeOffset start, bool economy, bool partial, int pauses, int refused)
    {
        internal readonly List<FreeCallTask> Calls = [];
        internal FreeCallJob Finish(string outcome) => new(id, start, economy, outcome, partial, pauses, refused, Calls);
    }

    public static async Task<FreeCallReport> ReadAsync(string root, IEventStore store,
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct, string? jobId = null)
    {
        var span = to - from;
        var prior = from - DateTimeOffset.MinValue < span ? DateTimeOffset.MinValue : from - span;
        var path = Path.Combine(root, "free-calls", "reservations.db");
        var entries = new Dictionary<string, Entry>();
        DateTimeOffset? since = null;
        if (File.Exists(path))
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            await db.OpenAsync(ct).ConfigureAwait(false);
            using var query = db.CreateCommand();
            query.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='sessions'";
            if ((long)query.ExecuteScalar()! > 0)
            {
                query.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='tracking'";
                query.CommandText = (long)query.ExecuteScalar()! > 0
                    ? "SELECT min(t) FROM (SELECT since AS t FROM tracking UNION ALL SELECT min(started) FROM sessions)"
                    : "SELECT min(started) FROM sessions";
                if (query.ExecuteScalar() is string first)
                    since = DateTimeOffset.Parse(first, CultureInfo.InvariantCulture);
                query.CommandText = "SELECT count(*) FROM pragma_table_info('calls') WHERE name='role'";
                var role = (long)query.ExecuteScalar()! > 0 ? "c.role" : "NULL";
                query.CommandText = $"""
                    SELECT s.session,s.started,s.economy,s.partial,s.pauses,s.refused,c.task,c.provider,c.model,
                           count(c.id),sum(c.status=429),sum(c.status=-1),sum(c.id IS NOT NULL AND c.status IS NULL),{role} AS role
                    FROM sessions s LEFT JOIN calls c ON c.session=s.session
                    WHERE s.started >= $from AND s.started < $to AND ($job IS NULL OR s.session=$job)
                    GROUP BY s.session,c.task,role,c.provider,c.model ORDER BY s.started,s.session,c.task,role,c.provider,c.model
                    """;
                query.Parameters.AddWithValue("$from", prior.ToUniversalTime().ToString("O"));
                query.Parameters.AddWithValue("$to", to.ToUniversalTime().ToString("O"));
                query.Parameters.AddWithValue("$job", (object?)jobId ?? DBNull.Value);
                using var reader = await query.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var id = reader.GetString(0);
                    if (!entries.TryGetValue(id, out var entry))
                        entries[id] = entry = new(id, DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture),
                            reader.GetBoolean(2), reader.GetBoolean(3), reader.GetInt32(4), reader.GetInt32(5));
                    if (!reader.IsDBNull(6))
                        entry.Calls.Add(new(reader.GetString(6), reader.GetString(7), reader.GetString(8),
                            new(reader.GetInt32(9), reader.IsDBNull(10) ? 0 : reader.GetInt32(10),
                                reader.IsDBNull(11) ? 0 : reader.GetInt32(11), reader.GetInt32(12)),
                            reader.IsDBNull(13) ? null : reader.GetString(13)));
                }
            }
        }
        var events = await store.ReadByTypesAsync([JobEventTypes.JobCreated, JobEventTypes.JobCompleted,
            JobEventTypes.JobFailed, JobEventTypes.JobCancelled, JobEventTypes.JobResumed, JobEventTypes.JobPauseRequested],
            prior, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        var outcomes = new Dictionary<string, string>();
        var missing = new Dictionary<string, DateTimeOffset>();
        foreach (var e in events)
        {
            var id = e.JobId ?? e.TaskId;
            if (jobId != null && jobId != id) continue;
            if (e.Type == JobEventTypes.JobCreated && !entries.ContainsKey(id) && e.OccurredAt < to)
                missing.TryAdd(id, e.OccurredAt);
            if (!entries.ContainsKey(id)) continue;
            outcomes[id] = e.Type switch
            {
                JobEventTypes.JobCompleted => Outcome(e.GetPayload<JobCompleted>()),
                JobEventTypes.JobFailed => "failed",
                JobEventTypes.JobPauseRequested => "paused",
                JobEventTypes.JobCancelled => outcomes.GetValueOrDefault(id) == "paused" ? "paused" : "cancelled",
                _ => "pending"
            };
        }
        var jobs = entries.Select(pair => pair.Value.Finish(outcomes.GetValueOrDefault(pair.Key, "pending"))).ToArray();
        var current = jobs.Where(j => j.Started >= from).ToArray();
        var now = Summarize(from, to, current, missing.Values.Count(t => t >= from));
        var before = Summarize(prior, from, jobs.Where(j => j.Started < from).ToArray(), missing.Values.Count(t => t < from));
        var savings = Comparable(now) && Comparable(before) && current.Select(j => j.Economy).Distinct().Count() == 1
            && jobs.Where(j => j.Started < from).Select(j => j.Economy).Distinct().Count() == 1
            ? FreeCallComparison.SavingsPercent(before.Requests, before.Approved, now.Requests, now.Approved) : null;
        return new(since, now, before, savings, current);
    }

    private static bool Comparable(FreeCallPeriod p) =>
        p.UntrackedJobs == 0 && p.PartialJobs == 0 && p.Pending == 0 && p.Requests > 0;

    private static string Outcome(JobCompleted completed) =>
        completed.PlanOnly ? "plan" : completed.Missing is { Count: > 0 } ? "failed" : "approved";

    private static FreeCallPeriod Summarize(DateTimeOffset from, DateTimeOffset to, FreeCallJob[] jobs, int missing)
    {
        var measured = jobs.Where(j => j.Outcome != "plan" && j.Tasks.Count > 0).ToArray();
        var approved = measured.Count(j => j.Outcome == "approved");
        var failed = measured.Count(j => j.Outcome == "failed");
        var cancelled = measured.Count(j => j.Outcome == "cancelled");
        var finished = approved + failed + cancelled;
        var byProvider = CountBy(t => t.Provider);
        var sent = byProvider.Values.Sum(p => p.Requests);
        return new(from, to, jobs.Length, missing, approved, failed, cancelled, measured.Length - finished,
            jobs.Count(j => j.PartialCoverage || j.Tasks.Any(t => t.Calls.Unconfirmed > 0)),
            jobs.Sum(j => j.Pauses), jobs.Sum(j => j.Refused), sent,
            approved == 0 ? null : (double)sent / approved, finished == 0 ? null : (double)approved / finished, byProvider,
            CountBy(t => t.Role ?? UnknownRole));

        Dictionary<string, FreeCallCounts> CountBy(Func<FreeCallTask, string> key) =>
            measured.SelectMany(j => j.Tasks).GroupBy(key).ToDictionary(g => g.Key,
                g => new FreeCallCounts(g.Sum(t => t.Calls.Requests), g.Sum(t => t.Calls.RateLimited),
                    g.Sum(t => t.Calls.TransportErrors), g.Sum(t => t.Calls.Unconfirmed)));
    }
}
