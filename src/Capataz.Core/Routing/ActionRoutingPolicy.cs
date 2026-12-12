namespace Capataz.Core.Routing;

public sealed record ActionRoutingPolicy(RouteAction Action, string DefaultEffort, string? MaxEffort, double MinQualityFloor,
    bool ProtectedUnderQuotaPressure, bool RequireDistinctFamilyFromAuthor, bool EscalateEffortBeforeFamily,
    double LatencyWeight, double CacheAffinityBonus,
    bool WeighAllEfforts = false, bool WeighAllModels = false);

public static class ActionRoutingPolicies
{
    /// <summary>Defaults of the spec (section 5), overridden by <see cref="MultidimensionalRoutingOptions.Actions"/>.</summary>
    public static ActionRoutingPolicy For(RouteAction action, MultidimensionalRoutingOptions o)
    {
        var d = action switch
        {
            RouteAction.Triage => new ActionRoutingPolicy(action, "none", null, 0.0, false, false, false, 0.35, o.CacheAffinityBonus),
            RouteAction.Scout => new ActionRoutingPolicy(action, "low", null, 0.0, false, false, false, 0.20, o.CacheAffinityBonus),
            RouteAction.Answer => new ActionRoutingPolicy(action, "low", null, 0.0, false, false, false, 0.25, o.CacheAffinityBonus),
            RouteAction.Direct => new ActionRoutingPolicy(action, "low", null, 0.0, false, false, false, 0.15, o.CacheAffinityBonus),
            RouteAction.Subtask => new ActionRoutingPolicy(action, "medium", null, 0.0, false, false, false, 0.10, o.CacheAffinityBonus),
            RouteAction.Plan => new ActionRoutingPolicy(action, "medium", null, 0.0, true, false, false, 0.05, o.CacheAffinityBonus),
            RouteAction.Review => new ActionRoutingPolicy(action, "medium", null, 0.0, true, true, false, 0.0, o.CacheAffinityBonus),
            _ => new ActionRoutingPolicy(action, "medium", null, 0.0, true, false, true, 0.0, o.CacheAffinityBonus)
        };
        if (!o.Actions.TryGetValue(action.ToString(), out var c)) return d;
        return d with
        {
            DefaultEffort = c.DefaultEffort ?? d.DefaultEffort,
            MaxEffort = c.MaxEffort ?? d.MaxEffort,
            MinQualityFloor = c.MinQualityFloor ?? d.MinQualityFloor,
            ProtectedUnderQuotaPressure = c.Protected ?? d.ProtectedUnderQuotaPressure,
            RequireDistinctFamilyFromAuthor = c.RequireDistinctFamily ?? d.RequireDistinctFamilyFromAuthor,
            EscalateEffortBeforeFamily = c.EscalateEffortBeforeFamily ?? d.EscalateEffortBeforeFamily,
            LatencyWeight = c.LatencyWeight ?? d.LatencyWeight,
            WeighAllEfforts = c.WeighAllEfforts ?? d.WeighAllEfforts,
            WeighAllModels = c.WeighAllModels ?? d.WeighAllModels
        };
    }
}
