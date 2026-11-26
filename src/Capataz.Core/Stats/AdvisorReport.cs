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
