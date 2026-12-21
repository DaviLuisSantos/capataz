namespace Capataz.Core.Contracts;

public sealed record ProviderSpend(string Provider, decimal SpentUsd, int Calls);

/// <param name="BanditLambdaPerUsd">The paced cost weight of the bandit (<c>Router.Bandit.Pacing</c>); null when not paced.</param>
public sealed record BudgetStatus(
    string Month,
    decimal MoneySpentUsd,
    decimal? MoneyLimitUsd,
    decimal SubscriptionEquivalentUsd,
    int ClaudeCallsToday,
    int? ClaudeCallsPerDay,
    int ClaudeCallsThisWeek,
    int? ClaudeCallsPerWeek,
    bool MoneyBlocked,
    bool ClaudeBlocked,
    double? BanditLambdaPerUsd = null,
    IReadOnlyList<ProviderSpend>? MoneyByProvider = null,
    IReadOnlyList<FreeQuotaSnapshot>? FreeQuotas = null);
