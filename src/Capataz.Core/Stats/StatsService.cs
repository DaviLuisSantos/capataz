using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Stats;

internal enum UsageRole { Lead, Worker, Escalation, Advisor, Visual, Text }

/// <summary>One paid-or-subscription call extracted from the event log.</summary>
internal sealed record UsageRecord(
    UsageRole Role,
    string Worker,
    bool IsMoney,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    long DurationMs,
    DateTimeOffset At,
    bool IsClaudeCall,
    long CachedInputTokens = 0,
    long CacheWriteInputTokens = 0,
    bool HasUsage = true,
    string? ApiKeyHash = null,
    string Provider = "",
    string? JobId = null,
    Contracts.ApiCallMetrics? ApiCalls = null,
    string? Model = null);

/// <summary>Turns usage-bearing events into <see cref="UsageRecord"/>s; shared by the stats service and the budget guard.</summary>
internal static class UsageCollector
{
    public static readonly string[] UsageTypes =
    [
        JobEventTypes.JobCreated,
        JobEventTypes.PlanCreated,
        JobEventTypes.PlanRejected,
        JobEventTypes.PlanAmended,
        JobEventTypes.SubtaskBlocked,
        EventTypes.WorkerFinished,
        JobEventTypes.RepairFinished,
        JobEventTypes.AdvisorAnswered,
        JobEventTypes.VisualFinished,
        JobEventTypes.TextFinished,
    ];

    public const string LeadName = "lead";
    public const string RouterName = "router";
    public const string AdvisorName = "advisor";
    public const string VisualCriticName = "visual-critic";
    public const string TextCriticName = "text-critic";
    private const string ClaudeWorkerName = "claude";

    public static string NormalizeProvider(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "unknown";
        var n = name.Trim().ToLowerInvariant();
        if (n.EndsWith("-lead", StringComparison.Ordinal)) n = n[..^5];
        return n switch
        {
            "dsh" or "deepseek" => "deepseek",
            "gemini" or "google" => "gemini",
            "copilot" => "copilot",
            "openrouter" or "opencode" => "openrouter",
            "lead" or "advisor" or "claude" => "claude",
            "codex" => "codex",
            _ => n,
        };
    }

    /// <summary>A name listed in the budget options wins; otherwise the worker's billing in the catalog decides.</summary>
    public static bool IsMoneyWorker(CapatazOptions options, string worker)
    {
        if (options.Budget.MoneyWorkers.Contains(worker, StringComparer.OrdinalIgnoreCase)) return true;
        if (options.Budget.SubscriptionWorkers.Contains(worker, StringComparer.OrdinalIgnoreCase)) return false;
        if (string.Equals(worker, "gemini", StringComparison.OrdinalIgnoreCase)) return true;
        // Single-turn calls on free models: not a worker of the catalog, and they cost nothing.
        if (string.Equals(worker, "openrouter", StringComparison.OrdinalIgnoreCase)) return false;
        return WorkerDefaults.Resolve(worker, options).Billing == WorkerBilling.Money;
    }

    public static List<UsageRecord> Collect(IEnumerable<TaskEvent> events, IEnumerable<TaskEvent> started, CapatazOptions options)
    {
        var workers = new Dictionary<string, WorkerStarted>();
        var repairs = new Dictionary<(string Task, string Target, int Rung, int Attempt, string Worker), string?>();
        var reviews = new Dictionary<(string Task, UsageRole Role), (string Provider, string? Model)>();
        var records = new List<UsageRecord>();
        foreach (var e in started.Concat(events).OrderBy(e => e.Id))
        {
            var first = records.Count;
            switch (e.Type)
            {
                case EventTypes.WorkerStarted:
                    workers[e.TaskId] = e.GetPayload<WorkerStarted>();
                    continue;
                case JobEventTypes.RepairStarted:
                {
                    var p = e.GetPayload<RepairStarted>();
                    repairs[(e.TaskId, p.Target, p.Rung, p.Attempt, p.Worker)] = p.Route?.Model;
                    continue;
                }
                case JobEventTypes.VisualStarted:
                {
                    var p = e.GetPayload<VisualStarted>();
                    reviews[(e.TaskId, UsageRole.Visual)] = (p.Provider, p.Model);
                    continue;
                }
                case JobEventTypes.TextStarted:
                {
                    var p = e.GetPayload<TextStarted>();
                    reviews[(e.TaskId, UsageRole.Text)] = (p.Provider, p.Model);
                    continue;
                }
                // The entry router's Claude call: it counts as a call, but it is not a plan.
                case JobEventTypes.JobCreated:
                    if (e.GetPayload<JobCreated>().Decision?.Usage is { } route)
                        records.Add(Lead(route, e.OccurredAt, options, ExtractNestedApiKeyHash(e.Payload, "decision", "usage")) with { Worker = RouterName });
                    break;
                case JobEventTypes.PlanCreated:
                {
                    var attempts = e.GetPayload<PlanCreated>().Attempts;
                    var hashes = ExtractAttemptApiKeyHashes(e.Payload, attempts.Count);
                    for (var i = 0; i < attempts.Count; i++)
                        records.Add(Lead(attempts[i], e.OccurredAt, options, hashes[i]));
                    break;
                }
                case JobEventTypes.PlanRejected:
                {
                    var attempts = e.GetPayload<PlanRejected>().Attempts;
                    var hashes = ExtractAttemptApiKeyHashes(e.Payload, attempts.Count);
                    for (var i = 0; i < attempts.Count; i++)
                        records.Add(Lead(attempts[i], e.OccurredAt, options, hashes[i]));
                    break;
                }
                case JobEventTypes.PlanAmended or JobEventTypes.SubtaskBlocked:
                    foreach (var usage in EffectivePlan.LeadCalls(e))
                        records.Add(Lead(usage, e.OccurredAt, options, 
                            TryGetPropertyIgnoreCase(e.Payload, "usage", out var called) ? ExtractApiKeyHash(called) : null));
                    break;
                case EventTypes.WorkerFinished:
                {
                    var p = e.GetPayload<WorkerFinished>();
                    var start = workers.GetValueOrDefault(e.TaskId);
                    var worker = start?.Worker ?? "unknown";
                    records.Add(Make(UsageRole.Worker, worker, p.Tokens, p.EstimatedCostUsd, p.DurationMs, e.OccurredAt,
                        string.Equals(worker, ClaudeWorkerName, StringComparison.OrdinalIgnoreCase), options,
                        ExtractApiKeyHash(e.Payload)) with { ApiCalls = p.ApiCalls, Model = start?.Model });
                    break;
                }
                // The advisor is always Claude on the subscription: it counts as a Claude call.
                case JobEventTypes.AdvisorAnswered:
                {
                    var p = e.GetPayload<AdvisorAnswered>();
                    records.Add(new UsageRecord(UsageRole.Advisor, AdvisorName, false, p.Tokens?.InputTokens ?? 0,
                        p.Tokens?.OutputTokens ?? 0, p.CostUsd ?? 0m, p.DurationMs, e.OccurredAt, true,
                        p.Tokens?.CachedInputTokens ?? 0, p.Tokens?.CacheWriteInputTokens ?? 0, p.Tokens is not null,
                        ExtractApiKeyHash(e.Payload), "claude", Model: p.Model));
                    break;
                }
                case JobEventTypes.VisualFinished:
                    Reviewed(e, e.GetPayload<VisualFinished>().Review, UsageRole.Visual, VisualCriticName);
                    break;
                case JobEventTypes.TextFinished:
                {
                    var text = e.GetPayload<TextFinished>();
                    Reviewed(e, text.Review, UsageRole.Text, TextCriticName);
                    foreach (var call in text.Unused ?? [])
                        Called(e, call.Provider, call.Model, call.Tokens, call.CostUsd, call.DurationMs, UsageRole.Text, TextCriticName);
                    break;
                }
                case JobEventTypes.RepairFinished:
                {
                    var p = e.GetPayload<RepairFinished>();
                    var role = p.Rung == 2 ? UsageRole.Escalation : UsageRole.Worker;
                    repairs.Remove((e.TaskId, p.Target, p.Rung, p.Attempt, p.Worker), out var model);
                    records.Add(Make(role, p.Worker, p.Tokens, p.CostUsd, p.DurationMs, e.OccurredAt, p.Rung == 2, options,
                        ExtractApiKeyHash(e.Payload)) with { Model = model });
                    break;
                }
            }
            // A worker run without a job is a standalone task; the other events are written on a job's own stream.
            var job = e.JobId ?? (e.Type == EventTypes.WorkerFinished ? null : e.TaskId);
            for (var i = first; i < records.Count; i++)
                records[i] = records[i] with { JobId = job };
        }
        return records;

        // Without a review nobody answered, so there is nothing to count.
        void Reviewed(TaskEvent e, CriticReview? r, UsageRole role, string critic)
        {
            reviews.Remove((e.TaskId, role), out var start);
            if (r is not null)
            {
                // A fallback provider may have answered instead of the one that started.
                var model = string.Equals(start.Provider, r.Provider, StringComparison.OrdinalIgnoreCase) ? start.Model : null;
                Called(e, r.Provider, model, r.Tokens, r.CostUsd, r.DurationMs, role, critic);
            }
        }

        void Called(TaskEvent e, string provider, string? model, TokenUsage? tokens, decimal? cost, long durationMs, UsageRole role, string critic)
        {
            var claude = string.Equals(provider, ClaudeWorkerName, StringComparison.OrdinalIgnoreCase);
            records.Add(Make(role, provider, tokens, cost, durationMs, e.OccurredAt, claude, options) with { Worker = critic, Model = model });
        }
    }

    public const string CodexLeadName = "codex-lead";

    public static bool IsCodexLead(LeadUsage u) =>
        string.Equals(u.Provider, "codex", StringComparison.OrdinalIgnoreCase);

    /// <summary>A lead or router that does not call Claude (Codex, dsh, OpenRouter...); older events have no provider and were Claude.</summary>
    public static bool IsNonClaudeLead(LeadUsage u) =>
        u.Provider is { Length: > 0 } p && !string.Equals(p, "claude", StringComparison.OrdinalIgnoreCase);

    public static IEnumerable<LeadUsage> LeadAttempts(IEnumerable<TaskEvent> events)
    {
        foreach (var e in events)
            foreach (var u in EffectivePlan.LeadCalls(e))
                yield return u;
    }

    /// <summary>The lead's provider decides whether it spends money (a dsh lead does), like a worker of that name.</summary>
    private static UsageRecord Lead(LeadUsage u, DateTimeOffset at, CapatazOptions options, string? apiKeyHash = null)
    {
        var other = IsNonClaudeLead(u);
        var name = !other ? LeadName : IsCodexLead(u) ? CodexLeadName : $"{u.Provider!.ToLowerInvariant()}-lead";
        var money = other && IsMoneyWorker(options, u.Provider!);
        var provider = NormalizeProvider(u.Provider is { Length: > 0 } p ? p : "claude");
        return new(UsageRole.Lead, name, money, u.Tokens?.InputTokens ?? 0, u.Tokens?.OutputTokens ?? 0, u.CostUsd ?? 0m, u.DurationMs, at, !other,
            u.Tokens?.CachedInputTokens ?? 0, u.Tokens?.CacheWriteInputTokens ?? 0, u.Tokens is not null, apiKeyHash, provider, Model: u.Model);
    }

    private static UsageRecord Make(UsageRole role, string worker, TokenUsage? tokens, decimal? cost, long durationMs, DateTimeOffset at, bool claudeCall, CapatazOptions options, string? apiKeyHash = null) =>
        new(role, worker, IsMoneyWorker(options, worker), tokens?.InputTokens ?? 0, tokens?.OutputTokens ?? 0, cost ?? 0m, durationMs, at, claudeCall,
            tokens?.CachedInputTokens ?? 0, tokens?.CacheWriteInputTokens ?? 0, tokens is not null, apiKeyHash, NormalizeProvider(worker));

    /// <summary>Sums <c>CostUsd</c> grouped by <see cref="UsageRecord.ApiKeyHash"/>; records without a hash are excluded.</summary>
    public static Dictionary<string, decimal> SumByKeyHash(IEnumerable<UsageRecord> records)
    {
        var byKey = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in records)
        {
            if (string.IsNullOrWhiteSpace(r.ApiKeyHash)) continue;
            byKey[r.ApiKeyHash] = byKey.GetValueOrDefault(r.ApiKeyHash) + r.CostUsd;
        }
        return byKey;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty(name, out value))
                return true;
            foreach (var prop in element.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static string? ExtractApiKeyHash(JsonElement element)
    {
        if (!TryGetPropertyIgnoreCase(element, "apiKeyHash", out var prop) || prop.ValueKind != JsonValueKind.String)
            return null;
        var value = prop.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string? ExtractNestedApiKeyHash(JsonElement element, string outer, string inner) =>
        TryGetPropertyIgnoreCase(element, outer, out var outerEl)
        && TryGetPropertyIgnoreCase(outerEl, inner, out var innerEl)
            ? ExtractApiKeyHash(innerEl)
            : null;

    private static string?[] ExtractAttemptApiKeyHashes(JsonElement element, int count)
    {
        var hashes = new string?[count];
        if (count == 0 || !TryGetPropertyIgnoreCase(element, "attempts", out var attemptsEl) || attemptsEl.ValueKind != JsonValueKind.Array)
            return hashes;
        var i = 0;
        foreach (var item in attemptsEl.EnumerateArray())
        {
            if (i >= count) break;
            hashes[i++] = ExtractApiKeyHash(item);
        }
        return hashes;
    }

    public static DateTimeOffset MonthStart(DateTimeOffset now) =>
        new(new DateTime(now.UtcDateTime.Year, now.UtcDateTime.Month, 1, 0, 0, 0, DateTimeKind.Utc));

    public static DateTimeOffset DayStart(DateTimeOffset now) =>
        new(DateTime.SpecifyKind(now.UtcDateTime.Date, DateTimeKind.Utc));

    /// <summary>Monday 00:00 UTC of the week containing <paramref name="now"/>.</summary>
    public static DateTimeOffset WeekStart(DateTimeOffset now)
    {
        var day = DayStart(now);
        return day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
    }
}

public sealed class StatsService(IEventReader store, IOptions<CapatazOptions> options) : IStatsService
{
    /// <summary>The log is what other installations send, without all the events <see cref="DeliveryStats"/> reads.</summary>
    public bool ReducedLog { get; init; }

    private static readonly string[] EventTypesRead =
    [
        ..UsageCollector.UsageTypes,
        JobEventTypes.JobCompleted,
        JobEventTypes.JobFailed,
        JobEventTypes.PlanRequested,
        JobEventTypes.SubtaskScheduled,
        JobEventTypes.JobReviewed,
    ];

    /// <summary>Job history shared by the outcome and activity breakdowns.</summary>
    private static readonly string[] JobHistoryTypes =
    [
        JobEventTypes.JobCreated,
        JobEventTypes.JobCompleted,
        JobEventTypes.JobFailed,
        JobEventTypes.JobCancelled,
        JobEventTypes.JobResumed,
        JobEventTypes.PlanApproved,
        JobEventTypes.JobMerged,
        JobEventTypes.JobDiscarded,
    ];

    private static readonly string[] OutcomeOrder =
    [
        JobOutcomes.Used, JobOutcomes.Answered, JobOutcomes.Pending, JobOutcomes.Discarded, JobOutcomes.Failed,
        JobOutcomes.Experiment, JobOutcomes.None,
    ];

    private static readonly string[] ActivityOrder =
    [
        JobActivities.Conversation, JobActivities.Question, JobActivities.Planning, JobActivities.Code,
        JobActivities.Unclassified,
    ];

    /// <summary>Sums local <c>CostUsd</c> / <c>EstimatedCostUsd</c> grouped by <c>ApiKeyHash</c>; records without a hash are excluded.</summary>
    public async Task<IReadOnlyDictionary<string, decimal>> GetLocalSpendByKeyHashAsync(
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        CancellationToken ct = default)
    {
        var start = from ?? DateTimeOffset.MinValue;
        var end = to ?? DateTimeOffset.MaxValue;
        var startedStart = start > DateTimeOffset.MinValue.AddDays(2) ? start.AddDays(-2) : DateTimeOffset.MinValue;

        var events = await store.ReadByTypesAsync(UsageCollector.UsageTypes, start, end, ct).ConfigureAwait(false);
        var started = await store.ReadByTypesAsync([EventTypes.WorkerStarted], startedStart, end, ct).ConfigureAwait(false);

        var usage = UsageCollector.Collect(events, started, options.Value);
        return UsageCollector.SumByKeyHash(usage);
    }

    public async Task<RequestEfficiencyReport> GetEfficiencyAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var (events, usage) = await ReadUsageAsync(from, to, ct).ConfigureAwait(false);
        var (approved, failed, _) = CountJobs(events);
        var jobs = approved + failed;
        var roles = Buckets(usage.GroupBy(u => u.Role switch
        {
            UsageRole.Lead => "planner",
            UsageRole.Worker => "worker",
            UsageRole.Visual or UsageRole.Text => "reviewer",
            UsageRole.Escalation => "escalation",
            UsageRole.Advisor => "advisor",
            _ => throw new InvalidOperationException($"Unknown usage role: {u.Role}"),
        }));
        var providers = Buckets(usage.GroupBy(u => UsageCollector.NormalizeProvider(u.Provider)));
        var requests = roles.Sum(bucket => bucket.ApiRequests);
        RequestBaseline? previous = null;
        var duration = to - from;
        if (duration > TimeSpan.Zero && from - DateTimeOffset.MinValue >= duration + TimeSpan.FromDays(2))
        {
            var (priorEvents, priorUsage) = await ReadUsageAsync(from - duration, from.AddTicks(-1), ct).ConfigureAwait(false);
            var (ok, bad, _) = CountJobs(priorEvents);
            var priorCalls = priorUsage.Sum(u => u.ApiCalls?.Requests ?? 1);
            previous = new(from - duration, from, ok + bad, ok, priorCalls,
                ok == 0 ? null : (double)priorCalls / ok, ok + bad == 0 ? null : (double)ok / (ok + bad));
        }
        return new(from, to, jobs, approved, failed, jobs == 0 ? 0 : (double)approved / jobs,
            requests, approved == 0 ? 0 : (double)requests / approved, roles, providers)
        {
            PreviousPeriod = previous,
            PartialCoverage = usage.Any(u => u.ApiCalls is null || u.Provider == "opencode")
        };
    }

    private static RequestEfficiencyBucket[] Buckets(IEnumerable<IGrouping<string, UsageRecord>> groups) =>
        groups.OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => new RequestEfficiencyBucket(
            group.Key, group.Count(), group.Sum(u => u.ApiCalls?.Requests ?? 1), group.Sum(u => u.ApiCalls?.Retries ?? 0),
            group.Sum(u => u.ApiCalls?.RateLimitHits ?? 0), group.Sum(u => u.ApiCalls?.Errors ?? 0),
            group.Sum(u => u.InputTokens), group.Sum(u => u.OutputTokens), group.Sum(u => u.CachedInputTokens),
            group.Sum(u => u.DurationMs))).ToArray();

    private async Task<(IReadOnlyList<TaskEvent> Events, List<UsageRecord> Usage)> ReadUsageAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var events = await store.ReadByTypesAsync(EventTypesRead, from, to, ct).ConfigureAwait(false);
        // A call can start before the range. Only repair starts within it also count as routes.
        var since = from > DateTimeOffset.MinValue.AddDays(2) ? from.AddDays(-2) : DateTimeOffset.MinValue;
        var started = await store.ReadByTypesAsync(
            [EventTypes.WorkerStarted, JobEventTypes.RepairStarted, JobEventTypes.VisualStarted, JobEventTypes.TextStarted],
            since, to, ct).ConfigureAwait(false);
        var routes = started.Where(e => e.Type == JobEventTypes.RepairStarted && e.OccurredAt >= from);
        return (events.Concat(routes).ToArray(), UsageCollector.Collect(events, started, options.Value));
    }

    private static (int Approved, int Failed, Dictionary<string, int> CompletedByDay) CountJobs(IReadOnlyList<TaskEvent> events)
    {
        var completedByDay = new Dictionary<string, int>();
        var approved = 0;
        var failed = 0;
        foreach (var e in events)
        {
            if (e.Type == JobEventTypes.JobCompleted)
            {
                var completed = e.GetPayload<JobCompleted>();
                if (completed.PlanOnly) continue;
                // A partial delivery is not what was asked.
                if (completed.Missing is { Count: > 0 }) failed++;
                else approved++;
            }
            else if (e.Type == JobEventTypes.JobFailed)
            {
                failed++;
            }
            else continue;
            var key = DateKey(e.OccurredAt);
            completedByDay[key] = completedByDay.GetValueOrDefault(key) + 1;
        }

        return (approved, failed, completedByDay);
    }

    public async Task<StatsReport> GetAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var (events, usage) = await ReadUsageAsync(from, to, ct).ConfigureAwait(false);
        var (approved, failed, completedByDay) = CountJobs(events);
        var jobs = approved + failed;
        var byWorker = usage
            .GroupBy(u => u.Worker, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            // By the records, not the group name: "dsh-lead" is not a worker of the catalog.
            .Select(g => new WorkerStats(g.Key, g.Any(u => u.IsMoney), Sum(g)))
            .ToList();

        var byProvider = usage
            .GroupBy(u => string.IsNullOrEmpty(u.Provider) ? "unknown" : u.Provider, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Sum(u => u.CostUsd))
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ProviderStats(g.Key, g.Any(u => u.IsMoney), Sum(g)))
            .ToList();

        var days = usage.Select(u => DateKey(u.At)).Concat(completedByDay.Keys).Distinct().Order(StringComparer.Ordinal);
        var byDay = days
            .Select(d => new DayStats(d, Sum(usage.Where(u => DateKey(u.At) == d)), completedByDay.GetValueOrDefault(d)))
            .ToList();

        var swarm = await SwarmAsync(events, from, to, ct).ConfigureAwait(false);
        var (byOutcome, byActivity) = await BreakdownsAsync(usage, ct).ConfigureAwait(false);
        var resilience = ResilienceStats.Compute(
            await store.ReadByTypesAsync(ResilienceStats.Types, from, to, ct).ConfigureAwait(false));
        return new StatsReport(
            from, to, jobs, approved,
            jobs == 0 ? 0 : (double)approved / jobs,
            Sum(usage),
            new RoleStats(
                Sum(usage.Where(u => u.Role == UsageRole.Lead)),
                Sum(usage.Where(u => u.Role == UsageRole.Worker)),
                Sum(usage.Where(u => u.Role == UsageRole.Escalation)),
                usage.Any(u => u.Role == UsageRole.Advisor) ? Sum(usage.Where(u => u.Role == UsageRole.Advisor)) : null,
                usage.Any(u => u.Role is UsageRole.Visual or UsageRole.Text)
                    ? Sum(usage.Where(u => u.Role is UsageRole.Visual or UsageRole.Text)) : null),
            byWorker,
            byDay,
            BuildLeadStats(events),
            BuildRouteStats(events),
            BuildReviewStats(events),
            byProvider,
            swarm,
            byOutcome,
            byActivity,
            resilience,
            ReducedLog ? null : await DeliveryAsync(from, to, ct).ConfigureAwait(false));
    }

    private async Task<DeliveryStats?> DeliveryAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        // A job may begin before the period, and be reviewed after it.
        var since = from > DateTimeOffset.MinValue.AddDays(30) ? from.AddDays(-30) : DateTimeOffset.MinValue;
        var events = await store.ReadByTypesAsync(DeliveryStats.Types, since, to, ct).ConfigureAwait(false);
        var reviews = await store.ReadByTypesAsync([JobEventTypes.JobReviewed], to, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        return DeliveryStats.Compute(events.Concat(reviews), from);
    }

    private sealed class JobFate
    {
        public JobCreated? Created;
        public bool Merged, Discarded;
        /// <summary>The type of the event that ended the job; null while it has not ended.</summary>
        public string? End;
        public bool PlanOnly, PlanApproved;
        public string? ContinuedBy;
        /// <summary>It had nothing to merge.</summary>
        public bool Answers => PlanOnly || Created is { Question: true } or { Chat: true } or { GitSync: not null };
    }

    private async Task<(IReadOnlyList<OutcomeStats>? Outcomes, IReadOnlyList<ActivityStats>? Activities)> BreakdownsAsync(
        IReadOnlyList<UsageRecord> usage, CancellationToken ct)
    {
        if (usage.Count == 0)
            return (null, null);
        // Creation can precede the period, and approval, continuation or merge can follow it.
        var log = await store.ReadByTypesAsync(JobHistoryTypes, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);

        var jobs = new Dictionary<string, JobFate>(StringComparer.Ordinal);
        JobFate Of(string id) => jobs.TryGetValue(id, out var fate) ? fate : jobs[id] = new JobFate();
        foreach (var e in log)
        {
            var id = e.JobId ?? e.TaskId;
            var job = Of(id);
            switch (e.Type)
            {
                case JobEventTypes.JobCreated:
                    job.Created = e.GetPayload<JobCreated>();
                    // In log order: the last continuation wins, but a question does not take the place of a change.
                    if (job.Created.ContinuesFrom is { } previous
                        && (!job.Answers || Of(previous).ContinuedBy is not { } other || Of(other).Answers))
                        Of(previous).ContinuedBy = id;
                    break;
                case JobEventTypes.JobCompleted:
                    job.End = e.Type;
                    job.PlanOnly = e.GetPayload<JobCompleted>().PlanOnly;
                    break;
                case JobEventTypes.JobFailed or JobEventTypes.JobCancelled:
                    job.End = e.Type;
                    break;
                case JobEventTypes.JobResumed or JobEventTypes.PlanApproved:
                    if (e.Type == JobEventTypes.PlanApproved) job.PlanApproved = true;
                    job.End = null;
                    break;
                case JobEventTypes.JobMerged:
                    job.Merged = true;
                    break;
                case JobEventTypes.JobDiscarded:
                    job.Discarded = true;
                    break;
            }
        }

        string Outcome(string id)
        {
            var job = Of(id);
            if (job.Created?.Paired is not null)
                return JobOutcomes.Experiment;
            // A job nobody merged or discarded ends as the last of those that continued it; a cycle stops the walk.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            // One with nothing to merge is walked through, but does not speak for the change it continued.
            for (var last = job; !job.Merged && !job.Discarded && last.ContinuedBy is { } next && seen.Add(id);)
            {
                last = Of(id = next);
                if (last.Merged || !last.Answers || job.Answers)
                    job = last;
            }

            if (job.Created?.Paired is not null) return JobOutcomes.Experiment;
            if (job.Merged) return JobOutcomes.Used;
            if (job.Discarded) return JobOutcomes.Discarded;
            if (job.End is null) return JobOutcomes.Pending;
            if (job.End != JobEventTypes.JobCompleted) return JobOutcomes.Failed;
            return job.Answers ? JobOutcomes.Answered : JobOutcomes.Pending;
        }

        string Activity(UsageRecord call)
        {
            if (call.JobId is not { } id) return JobActivities.Code;
            var job = Of(id);
            if (job.Created is not { } created) return JobActivities.Unclassified;
            if (created.Chat) return JobActivities.Conversation;
            if (created.Question) return JobActivities.Question;
            if (call.Role == UsageRole.Lead || (created.PlanOnly && !job.PlanApproved))
                return JobActivities.Planning;
            return JobActivities.Code;
        }

        static int DistinctJobs(IEnumerable<UsageRecord> calls) =>
            calls.Select(u => u.JobId).OfType<string>().Distinct(StringComparer.Ordinal).Count();

        var outcomes = usage
            .GroupBy(u => u.JobId is { } id ? Outcome(id) : JobOutcomes.None)
            .OrderBy(g => Array.IndexOf(OutcomeOrder, g.Key))
            .Select(g => new OutcomeStats(g.Key, DistinctJobs(g), Sum(g)))
            .ToList();
        var activities = usage.GroupBy(Activity)
            .OrderBy(g => Array.IndexOf(ActivityOrder, g.Key))
            .Select(g =>
            {
                var totals = Sum(g);
                var models = g.GroupBy(u => string.IsNullOrWhiteSpace(u.Model) ? "unknown" : u.Model)
                    .Select(m => new ModelStats(m.Key, Sum(m)))
                    .OrderByDescending(m => m.Totals.Calls)
                    .ThenBy(m => m.Model, StringComparer.Ordinal)
                    .ToList();
                return new ActivityStats(g.Key, DistinctJobs(g), totals, (double)totals.DurationMs / totals.Calls, models);
            }).ToList();
        return (outcomes, activities);
    }

    /// <summary>Only the logs of the jobs that ended in the period and had a plan with more than one subtask are read whole.</summary>
    private async Task<SwarmStats?> SwarmAsync(IReadOnlyList<TaskEvent> events, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var ended = events.Where(e => e.Type is JobEventTypes.JobCompleted or JobEventTypes.JobFailed)
            .Select(e => e.TaskId).ToHashSet(StringComparer.Ordinal);
        // A plan may be older than the range: the job waited for quota, or was resumed days later.
        var since = from > DateTimeOffset.MinValue.AddDays(30) ? from.AddDays(-30) : from;
        var plans = await store.ReadByTypesAsync([JobEventTypes.PlanCreated], since, to, ct).ConfigureAwait(false);
        var logs = new List<IReadOnlyList<TaskEvent>>();
        foreach (var id in plans.Where(e => ended.Contains(e.TaskId) && e.GetPayload<PlanCreated>().Plan.Subtasks.Count > 1)
            .Select(e => e.TaskId).Distinct())
        {
            // The log of another installation may have lost its beginning.
            if (await store.ReadJobAsync(id, 0, ct).ConfigureAwait(false) is { Count: > 0 } log)
                logs.Add(log);
        }
        return SwarmStats.Compute(logs, DateTimeOffset.UtcNow);
    }

    /// <summary>Null when no job was reviewed in the period.</summary>
    private static ReviewStats? BuildReviewStats(IEnumerable<TaskEvent> events)
    {
        var latest = events.Where(e => e.Type == JobEventTypes.JobReviewed && e.JobId is not null)
            .OrderBy(e => e.Id)
            .GroupBy(e => e.JobId!, StringComparer.Ordinal)
            .Select(g => g.Last().GetPayload<JobReviewed>().Verdict)
            .ToList();
        if (latest.Count == 0)
            return null;
        var wrong = latest.Count(v => v == ReviewVerdicts.Wrong);
        return new ReviewStats(latest.Count, latest.Count(v => v == ReviewVerdicts.Correct), wrong,
            latest.Count(v => v == ReviewVerdicts.Partial), (double)wrong / latest.Count);
    }

    /// <summary>Events written before routes were recorded carry none and are not counted.</summary>
    private static RouteStats? BuildRouteStats(IEnumerable<TaskEvent> events)
    {
        int calls = 0, diverged = 0;
        var byReason = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in events)
        {
            var route = e.Type switch
            {
                JobEventTypes.PlanRequested => e.GetPayload<PlanRequested>().Route,
                JobEventTypes.SubtaskScheduled => e.GetPayload<SubtaskScheduled>().Route,
                JobEventTypes.RepairStarted => e.GetPayload<RepairStarted>().Route,
                _ => null,
            };
            if (route is null) continue;
            calls++;
            if (route.Diverged) diverged++;
            byReason[route.Reason] = byReason.GetValueOrDefault(route.Reason) + 1;
        }
        return calls == 0 ? null : new RouteStats(calls, diverged, byReason);
    }

    private static LeadStats? BuildLeadStats(IEnumerable<TaskEvent> events)
    {
        int plans = 0, turns = 0, codex = 0;
        long cacheRead = 0, cacheWrite = 0;
        var byModel = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in UsageCollector.LeadAttempts(events))
        {
            plans++;
            turns += u.Turns ?? 0;
            cacheRead += u.Tokens?.CachedInputTokens ?? 0;
            cacheWrite += u.Tokens?.CacheWriteInputTokens ?? 0;
            if (UsageCollector.IsCodexLead(u)) { codex++; continue; }
            var model = string.IsNullOrWhiteSpace(u.Model) ? "unknown" : u.Model;
            byModel[model] = byModel.GetValueOrDefault(model) + 1;
        }
        return plans == 0 ? null : new LeadStats(plans, turns, cacheRead, cacheWrite, byModel, codex);
    }

    private static string DateKey(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd");

    private static Totals Sum(IEnumerable<UsageRecord> records)
    {
        long input = 0, output = 0, duration = 0;
        decimal money = 0, sub = 0;
        long cacheRead = 0, cacheWrite = 0;
        int calls = 0, withoutUsage = 0;
        foreach (var r in records)
        {
            input += r.InputTokens;
            output += r.OutputTokens;
            cacheRead += r.CachedInputTokens;
            cacheWrite += r.CacheWriteInputTokens;
            duration += r.DurationMs;
            if (r.IsMoney) money += r.CostUsd; else sub += r.CostUsd;
            calls++;
            if (!r.HasUsage) withoutUsage++;
        }
        return new Totals(input, output, new CostPair(money, sub), duration, calls, cacheRead, cacheWrite, withoutUsage);
    }
}
