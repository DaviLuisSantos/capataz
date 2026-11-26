using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Stats;

public sealed record RuleAgreement(string Rule, int Decisions, int Agreed);

public sealed record AdvisorDivergence(string JobId, DateTimeOffset At, string Suggested, string Chosen, string Rule);

/// <summary>ReadyToEnable = Decisions >= 20 &amp;&amp; Rate >= 0.8 &amp;&amp; ClaudeOverCheap == 0.</summary>
public sealed record AdvisorReport(int Decisions, int Agreed, double Rate, int ClaudeOverCheap, bool ReadyToEnable,
    IReadOnlyList<RuleAgreement> ByRule, IReadOnlyList<AdvisorDivergence> Divergences);

public interface IAdvisorReportService
{
    Task<AdvisorReport> GetAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}

/// <summary>
/// Compares the advice recorded on each job created in the period with what was chosen. A choice fixed by the request
/// (named workers, or no router decision at all) always counts; a routed one counts only if its job completed.
/// Plan-only jobs and escalations (not a request of their own) never count.
/// </summary>
public sealed class AdvisorReportService(IEventStore store, IOptions<CapatazOptions> options) : IAdvisorReportService
{
    public const int MinDecisions = 20;
    public const double MinRate = 0.8;

    private const string ClaudeWorkerName = "claude";

    public async Task<AdvisorReport> GetAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var created = await store.ReadByTypesAsync([JobEventTypes.JobCreated], from, to, ct).ConfigureAwait(false);
        // A job created near the end of the period may complete after it.
        var completed = (await store
                .ReadByTypesAsync([JobEventTypes.JobCompleted], from, DateTimeOffset.MaxValue, ct).ConfigureAwait(false))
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
            if (job.Advice is not { } advice || job.PlanOnly || job.EscalatedFrom is not null)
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
        return new AdvisorReport(decisions, agreed, rate, claudeOverCheap,
            decisions >= MinDecisions && rate >= MinRate && claudeOverCheap == 0,
            byRule.Select(r => new RuleAgreement(r.Key, r.Value.Decisions, r.Value.Agreed)).ToList(),
            divergences);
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
