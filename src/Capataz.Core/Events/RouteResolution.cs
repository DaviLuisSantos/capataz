namespace Capataz.Core.Events;

public sealed record RouteResolution(string Role, string PlannedWorker, string? PlannedModel, string? PlannedEffort,
    string Worker, string? Model, string? Effort, string Reason,
    string? Action = null, double? ShadowPrice = null, IReadOnlyList<RouteCandidateScore>? Top = null)
{
    public bool Diverged =>
        !string.Equals(PlannedWorker, Worker, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(PlannedModel, Model, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(PlannedEffort, Effort, StringComparison.OrdinalIgnoreCase);
}

public static class RouteReasons
{
    public const string Request = "request", Router = "router", Rules = "rules", Advisor = "advisor",
        Plan = "plan", BudgetSwap = "budget_swap", Quota = "quota", Repair = "repair", LeadFallback = "lead_fallback",
        EscalationModel = "escalation_model", EscalationProvider = "escalation_provider",
        CrossModelRepair = "cross_model_repair", RouterFallback = "router_fallback",
        WorkerFallback = "worker_fallback", RepairRace = "repair_race", QuotaSwap = "quota_swap", Spread = "spread",
        Privacy = "privacy";
}
