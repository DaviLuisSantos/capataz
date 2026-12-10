using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Stats;

public sealed record RuleAgreement(string Rule, int Decisions, int Agreed);

public sealed record AdvisorDivergence(string JobId, DateTimeOffset At, string Suggested, string Chosen, string Rule);

/// <summary>ReadyToEnable = Decisions >= 20 &amp;&amp; Rate >= 0.8 &amp;&amp; ClaudeOverCheap == 0.</summary>
public sealed record AdvisorReport(int Decisions, int Agreed, double Rate, int ClaudeOverCheap, bool ReadyToEnable,
    IReadOnlyList<RuleAgreement> ByRule, IReadOnlyList<AdvisorDivergence> Divergences, OffPolicyReport? OffPolicy = null,
    IReadOnlyList<PlanTrialArm>? PlanTrial = null, IReadOnlyList<PlanTrialArm>? PlanTrialBySignals = null,
    IReadOnlyList<ExplorerTrialArm>? ExplorerTrial = null, KnnPriorReport? KnnPrior = null);

/// <summary>
/// One arm of the lead trial ("lead" or "direct") over the jobs that ended. A direct job that failed and was retried
/// through the lead counts as one: its success is the retry's, its cost and time are the sum of both.
/// </summary>
public sealed record PlanTrialArm(string Arm, int N, double Rate, double WilsonLow, double WilsonHigh, double MeanCostUsd,
    double MedianSeconds, int Escalated);

/// <summary>
/// One arm of the explorer trial (<see cref="LeadOptions.ExplorerTrialRate"/>: "explorer" or "none") over the planned
/// jobs that ended and whose lead ran (a reused plan has none). Approved = the job completed. Lead cost, turns and input
/// tokens are the sum over its planning attempts; the explorer cost is that of its read-only run.
/// </summary>
public sealed record ExplorerTrialArm(string Arm, int N, double ApprovedRate, double WilsonLow, double WilsonHigh,
    double MeanLeadCostUsd, double MeanLeadTurns, double MeanLeadInputTokens, double MeanExplorerCostUsd, double MeanPropensity);

public interface IAdvisorReportService
{
    Task<AdvisorReport> GetAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}

/// <summary>
/// Compares the advice recorded on each job created in the period with what was chosen. A choice fixed by the request
/// (named workers, or no router decision at all) always counts; a routed one counts only if its job completed.
/// Plan-only jobs and escalations (not a request of their own) never count.
/// The off-policy block uses only the decisions the bandit applied, and keeps the failed and cancelled jobs. The kNN
/// block (<see cref="KnnPriorEvaluation"/>) needs the past runs of <paramref name="arms"/>; without it, it is null.
/// </summary>
public sealed class AdvisorReportService(IEventStore store, IOptions<CapatazOptions> options, IArmStatsSource? arms = null,
    ITaskEmbedder? embedder = null) : IAdvisorReportService
{
    public const int MinDecisions = 20;
    public const double MinRate = 0.8;

    private const string ClaudeWorkerName = "claude";

    public async Task<AdvisorReport> GetAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var created = await store.ReadByTypesAsync([JobEventTypes.JobCreated], from, to, ct).ConfigureAwait(false);
        // A job created near the end of the period may complete after it.
        var outcomes = await store.ReadByTypesAsync(
            [JobEventTypes.JobCompleted, JobEventTypes.JobFailed, JobEventTypes.JobCancelled, JobEventTypes.JobResumed],
            from, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        var completed = outcomes
            .Where(e => e.Type == JobEventTypes.JobCompleted)
            .Select(e => e.TaskId)
            .ToHashSet(StringComparer.Ordinal);

        var decisions = 0;
        var agreed = 0;
        var claudeOverCheap = 0;
        var byRule = new SortedDictionary<string, (int Decisions, int Agreed)>(StringComparer.Ordinal);
        var divergences = new List<AdvisorDivergence>();

        foreach (var e in created)
        {
            var job = e.GetPayload<JobCreated>();
            if (job.Advice is not { } advice || job.PlanOnly || job.EscalatedFrom is not null || job.Paired is not null)
                continue;
            var fixedByRequest = job.Decision is not { AutoWorkers: true };
            if (!fixedByRequest && !completed.Contains(e.TaskId))
                continue;
            if ((job.Decision?.Worker ?? job.AllowedWorkers.FirstOrDefault()) is not { } worker)
                continue;

            var exit = job.Question ? "answer" : job.SkipPlan ? "direct" : "plan";
            var agrees = Same(advice.Exit, exit) && Same(advice.Worker, worker);

            decisions++;
            var rule = byRule.GetValueOrDefault(advice.Rule);
            byRule[advice.Rule] = (rule.Decisions + 1, rule.Agreed + (agrees ? 1 : 0));
            if (agrees)
            {
                agreed++;
                continue;
            }

            if (IsClaudeOverCheap(advice.Worker, worker))
                claudeOverCheap++;
            divergences.Add(new AdvisorDivergence(e.TaskId, e.OccurredAt,
                $"{advice.Exit}/{advice.Worker}", $"{exit}/{worker}", advice.Rule));
        }

        var rate = decisions == 0 ? 0 : (double)agreed / decisions;
        var planTrial = await PlanTrialAsync(created, from, ct).ConfigureAwait(false);
        return new AdvisorReport(decisions, agreed, rate, claudeOverCheap,
            decisions >= MinDecisions && rate >= MinRate && claudeOverCheap == 0,
            byRule.Select(r => new RuleAgreement(r.Key, r.Value.Decisions, r.Value.Agreed)).ToList(),
            divergences,
            await OffPolicyAsync(created, outcomes, from, ct).ConfigureAwait(false),
            planTrial.ByArm, planTrial.BySignals,
            await ExplorerTrialAsync(created, from, ct).ConfigureAwait(false),
            await KnnPriorAsync(created, outcomes, from, to, ct).ConfigureAwait(false));
    }

    /// <summary>Null without a source of past runs.</summary>
    private async Task<KnnPriorReport?> KnnPriorAsync(IReadOnlyList<TaskEvent> created, IReadOnlyList<TaskEvent> outcomes,
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (arms is null)
            return null;
        var settings = options.Value;
        var history = await arms.ObservationsAsync(from - TimeSpan.FromDays(Math.Max(0, settings.Router.HistoryDays)), ct)
            .ConfigureAwait(false);
        var logged = EndedBanditDecisions(created, outcomes)
            .Select(x => new ReplayDecision(x.Event.OccurredAt, x.Job.Prompt, x.Trace.TaskKind, x.Trace.RepoKey,
                x.Trace.EligibleArms, x.Trace.SuggestedArm, x.Trace.SuggestedPropensity, x.Success ? 1 : 0))
            .ToList();
        return KnnPriorEvaluation.Evaluate(history, logged, from, to, settings.Router.Bandit, settings.Router.HalfLifeDays,
            settings.Router.HistoryDays,
            worker => WorkerDefaults.Resolve(worker, settings).Billing == WorkerBilling.Subscription,
            embedder ?? HashedTextEmbedder.Default);
    }

    /// <summary>
    /// The decisions the bandit applied to a direct job (in a planned job the lead picks the worker of each subtask, so
    /// the bandit's arm is not what ran) whose job has ended; a job resumed after failing is still running.
    /// </summary>
    private static List<(TaskEvent Event, JobCreated Job, BanditTrace Trace, bool Success)> EndedBanditDecisions(
        IReadOnlyList<TaskEvent> created, IReadOnlyList<TaskEvent> outcomes)
    {
        var last = outcomes.GroupBy(e => e.TaskId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.MaxBy(e => e.Id)!.Type, StringComparer.Ordinal);

        var ended = new List<(TaskEvent, JobCreated, BanditTrace, bool)>();
        foreach (var e in created)
        {
            var job = e.GetPayload<JobCreated>();
            if (job.PlanOnly || !job.SkipPlan || job.EscalatedFrom is not null
                || job.Decision?.Bandit is not { Applied: true } trace)
                continue;
            if (!last.TryGetValue(e.TaskId, out var type) || type == JobEventTypes.JobResumed)
                continue;
            ended.Add((e, job, trace, type == JobEventTypes.JobCompleted));
        }

        return ended;
    }

    /// <summary>The arm of a drawn job split by its plan-skip signals: "direct+signals" when every signal fired.</summary>
    public static string SignalsArm(string arm, PlanSignals signals) => arm + (signals.AllowSkip ? "+signals" : "-signals");

    /// <summary>Null without any planned job of the explorer trial whose lead ran and that has ended.</summary>
    private async Task<IReadOnlyList<ExplorerTrialArm>?> ExplorerTrialAsync(
        IReadOnlyList<TaskEvent> created, DateTimeOffset from, CancellationToken ct)
    {
        var drawn = created
            .Select(e => (Event: e, Job: e.GetPayload<JobCreated>()))
            .Where(x => x.Job.ExplorerTrial is not null && x.Job.EscalatedFrom is null)
            .ToList();
        if (drawn.Count == 0)
            return null;

        var events = await store.ReadByTypesAsync(
            [JobEventTypes.JobCompleted, JobEventTypes.JobFailed, JobEventTypes.JobCancelled, JobEventTypes.JobResumed,
                JobEventTypes.PlanCreated, JobEventTypes.PlanRejected, JobEventTypes.ScoutFinished],
            from, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        var lead = new Dictionary<string, (decimal Cost, int Turns, long Input, bool Ran)>(StringComparer.Ordinal);
        var explorer = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var ends = new Dictionary<string, TaskEvent>(StringComparer.Ordinal);
        foreach (var e in events)
        {
            switch (e.Type)
            {
                case JobEventTypes.PlanCreated or JobEventTypes.PlanRejected:
                    var attempts = e.Type == JobEventTypes.PlanCreated
                        ? e.GetPayload<PlanCreated>().Attempts
                        : e.GetPayload<PlanRejected>().Attempts;
                    var sum = lead.GetValueOrDefault(e.TaskId);
                    lead[e.TaskId] = (sum.Cost + attempts.Sum(a => a.CostUsd ?? 0), sum.Turns + attempts.Sum(a => a.Turns ?? 0),
                        sum.Input + attempts.Sum(a => a.Tokens is { } t ? t.InputTokens + t.CachedInputTokens + t.CacheWriteInputTokens : 0),
                        sum.Ran || attempts.Count > 0);
                    break;
                case JobEventTypes.ScoutFinished:
                    var run = e.GetPayload<ScoutFinished>();
                    if (run.SubtaskId == Scout.ExplorerSubtaskId)
                        explorer[e.TaskId] = explorer.GetValueOrDefault(e.TaskId) + run.CostUsd;
                    break;
                default:
                    if (!ends.TryGetValue(e.TaskId, out var last) || e.Id > last.Id)
                        ends[e.TaskId] = e;
                    break;
            }
        }

        var runs = new List<(string Arm, bool Approved, decimal LeadCost, int Turns, long Input, decimal ExplorerCost, double Propensity)>();
        foreach (var (e, job) in drawn)
        {
            // Still running, resumed and not ended again, or planned from a reused plan (no lead ran).
            if (!ends.TryGetValue(e.TaskId, out var end) || end.Type == JobEventTypes.JobResumed
                || !lead.TryGetValue(e.TaskId, out var usage) || !usage.Ran)
                continue;
            runs.Add((job.ExplorerTrial!.Arm, end.Type == JobEventTypes.JobCompleted, usage.Cost, usage.Turns, usage.Input,
                explorer.GetValueOrDefault(e.TaskId), job.ExplorerTrial.Propensity));
        }

        if (runs.Count == 0)
            return null;
        return runs.GroupBy(r => r.Arm, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g =>
            {
                var n = g.Count();
                var approved = g.Count(r => r.Approved);
                var (low, high) = ArmStatistics.Wilson(approved, n);
                return new ExplorerTrialArm(g.Key, n, (double)approved / n, low, high, g.Average(r => (double)r.LeadCost),
                    g.Average(r => (double)r.Turns), g.Average(r => (double)r.Input), g.Average(r => (double)r.ExplorerCost),
                    g.Average(r => r.Propensity));
            })
            .ToList();
    }

    /// <summary>
    /// Each arm null without any drawn job that has ended; <c>BySignals</c> only over the drawn jobs that recorded their
    /// plan-skip signals.
    /// </summary>
    private async Task<(IReadOnlyList<PlanTrialArm>? ByArm, IReadOnlyList<PlanTrialArm>? BySignals)> PlanTrialAsync(
        IReadOnlyList<TaskEvent> created, DateTimeOffset from, CancellationToken ct)
    {
        var drawn = created
            .Select(e => (Event: e, Job: e.GetPayload<JobCreated>()))
            .Where(x => x.Job.Decision?.PlanTrial is not null && x.Job.EscalatedFrom is null)
            .ToList();
        if (drawn.Count == 0)
            return (null, null);

        var events = await store.ReadByTypesAsync(
            [JobEventTypes.JobCompleted, JobEventTypes.JobFailed, JobEventTypes.JobCancelled, JobEventTypes.JobResumed,
                JobEventTypes.JobEscalated, JobEventTypes.PlanCreated, JobEventTypes.PlanRejected],
            from, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        var costs = await JobCostsAsync(from, ct).ConfigureAwait(false);
        foreach (var e in events.Where(e => e.Type is JobEventTypes.PlanCreated or JobEventTypes.PlanRejected))
        {
            var attempts = e.Type == JobEventTypes.PlanCreated
                ? e.GetPayload<PlanCreated>().Attempts
                : e.GetPayload<PlanRejected>().Attempts;
            costs[e.TaskId] = costs.GetValueOrDefault(e.TaskId) + attempts.Sum(a => a.CostUsd ?? 0);
        }

        var ends = events
            .Where(e => e.Type is not (JobEventTypes.JobEscalated or JobEventTypes.PlanCreated or JobEventTypes.PlanRejected))
            .GroupBy(e => e.TaskId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.MaxBy(e => e.Id)!, StringComparer.Ordinal);
        var retries = events.Where(e => e.Type == JobEventTypes.JobEscalated)
            .GroupBy(e => e.TaskId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last().GetPayload<JobEscalated>().NewJobId, StringComparer.Ordinal);

        var runs = new List<(string Arm, string? Signals, bool Success, double Cost, double Seconds, bool Escalated)>();
        foreach (var (e, job) in drawn)
        {
            var last = e.TaskId;
            var cost = costs.GetValueOrDefault(last);
            var escalated = false;
            // One planned retry at most, but the chain is followed as far as it goes.
            for (var hops = 0; hops < 4 && retries.TryGetValue(last, out var next); hops++)
            {
                last = next;
                cost += costs.GetValueOrDefault(last);
                escalated = true;
            }

            // Still running, or resumed and not ended again.
            if (!ends.TryGetValue(last, out var end) || end.Type == JobEventTypes.JobResumed)
                continue;
            var arm = job.Decision!.PlanTrial!.Arm;
            runs.Add((arm, job.Decision.PlanSignals is { } signals ? SignalsArm(arm, signals) : null,
                end.Type == JobEventTypes.JobCompleted, (double)cost,
                Math.Max(0, (end.OccurredAt - e.OccurredAt).TotalSeconds), escalated));
        }

        if (runs.Count == 0)
            return (null, null);
        var withSignals = runs.Where(r => r.Signals is not null).Select(r => r with { Arm = r.Signals! }).ToList();
        return (Summarize(runs), withSignals.Count == 0 ? null : Summarize(withSignals));
    }

    private static IReadOnlyList<PlanTrialArm> Summarize(
        IEnumerable<(string Arm, string? Signals, bool Success, double Cost, double Seconds, bool Escalated)> runs) =>
        runs.GroupBy(r => r.Arm, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g =>
            {
                var n = g.Count();
                var successes = g.Count(r => r.Success);
                var (low, high) = ArmStatistics.Wilson(successes, n);
                var seconds = g.Select(r => r.Seconds).Order().ToList();
                var median = n % 2 == 1 ? seconds[n / 2] : (seconds[n / 2 - 1] + seconds[n / 2]) / 2;
                return new PlanTrialArm(g.Key, n, (double)successes / n, low, high, g.Average(r => r.Cost), median,
                    g.Count(r => r.Escalated));
            })
            .ToList();

    /// <summary>Null without any applied bandit decision whose job has ended.</summary>
    private async Task<OffPolicyReport?> OffPolicyAsync(IReadOnlyList<TaskEvent> created, IReadOnlyList<TaskEvent> outcomes,
        DateTimeOffset from, CancellationToken ct)
    {
        var ended = EndedBanditDecisions(created, outcomes);
        if (ended.Count == 0)
            return null;

        var costs = await JobCostsAsync(from, ct).ConfigureAwait(false);
        var log = new List<LoggedDecision>(ended.Count);
        var context = new Dictionary<LoggedDecision, string>(ReferenceEqualityComparer.Instance);
        var observations = new List<ArmObservation>(ended.Count);
        foreach (var (e, _, trace, success) in ended)
        {
            var arm = trace.SuggestedArm.ToLowerInvariant();
            var eligible = trace.EligibleArms.Select(a => a.ToLowerInvariant()).Append(arm)
                .Distinct(StringComparer.Ordinal).ToList();
            var decision = new LoggedDecision(arm, trace.SuggestedPropensity, success ? 1 : 0, eligible);
            log.Add(decision);
            context[decision] = $"kind:{trace.TaskKind}";
            var (worker, model) = ArmIds.Parse(arm);
            observations.Add(new ArmObservation(arm, worker, model, trace.TaskKind, trace.RepoKey, success,
                costs.TryGetValue(e.TaskId, out var cost) ? cost : null, 0, e.OccurredAt));
        }

        var stats = ScopedArmStats.Build(observations, observations.Max(o => o.At), options.Value.Router.HalfLifeDays);

        // r̂: mean of the decayed Beta(1 + successes, 1 + failures) of the arm for this kind of task.
        double RewardModel(LoggedDecision d, string arm)
        {
            var (s, f) = stats.Get(arm, context[d]);
            return (s + 1) / (s + f + 2);
        }

        var summaries = observations.GroupBy(o => o.ArmId, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g =>
            {
                var n = g.Count();
                var successes = g.Count(o => o.Success);
                var (low, high) = ArmStatistics.Wilson(successes, n);
                var meanCost = g.Where(o => o.CostUsd is not null).Select(o => (double)o.CostUsd!.Value)
                    .DefaultIfEmpty(0).Average();
                return new ArmSummary(g.Key, n, (double)successes / n, low, high, meanCost);
            })
            .ToList();

        PolicyEstimate Estimate(string name, IReadOnlyList<LoggedDecision> over, Func<LoggedDecision, string, double> policy) =>
            new(name, OffPolicy.Snips(over, policy), OffPolicy.DoublyRobust(over, policy, RewardModel),
                OffPolicy.Ess(over, policy));

        // "Always X" is judged only where X could have been chosen.
        var estimates = log.SelectMany(d => d.EligibleArms)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(arm => Estimate($"sempre {arm}", log.Where(d => d.EligibleArms.Contains(arm)).ToList(),
                (_, a) => a == arm ? 1 : 0))
            .ToList();

        var greedy = log.ToDictionary(d => d, d => d.EligibleArms.MaxBy(a => RewardModel(d, a))!,
            (IEqualityComparer<LoggedDecision>)ReferenceEqualityComparer.Instance);
        estimates.Add(Estimate("greedy-média", log, (d, a) => a == greedy[d] ? 1 : 0));

        return new OffPolicyReport(log.Count, summaries, estimates);
    }

    /// <summary>Reported cost of each job: its worker runs and repairs.</summary>
    private async Task<Dictionary<string, decimal>> JobCostsAsync(DateTimeOffset from, CancellationToken ct)
    {
        var events = await store.ReadByTypesAsync([EventTypes.WorkerFinished, JobEventTypes.RepairFinished],
            from, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        var costs = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var e in events)
        {
            var cost = e.Type == EventTypes.WorkerFinished
                ? e.GetPayload<WorkerFinished>().EstimatedCostUsd
                : e.GetPayload<RepairFinished>().CostUsd;
            if (e.JobId is { } jobId && cost is { } value)
                costs[jobId] = costs.GetValueOrDefault(jobId) + value;
        }

        return costs;
    }

    private bool IsClaudeOverCheap(string suggested, string chosen)
    {
        if (!Same(suggested, ClaudeWorkerName) || Same(chosen, ClaudeWorkerName))
            return false;
        var entry = WorkerDefaults.Resolve(chosen, options.Value);
        return entry.Billing == WorkerBilling.Money
            || entry.CostRank < WorkerDefaults.Resolve(suggested, options.Value).CostRank;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
