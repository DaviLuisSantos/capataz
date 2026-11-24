namespace Capataz.Core.Budget;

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
    bool ClaudeBlocked);
