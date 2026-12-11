using Capataz.Core.Jobs;

namespace Capataz.Core.Routing;

public enum RouteAction
{
    Triage,   // initial classification (router)
    Scout,    // read-only exploration before planning/editing
    Answer,   // question without file edits
    Plan,     // planning / decomposition (lead)
    Direct,   // direct change without a prior plan
    Subtask,  // subtask of a plan
    Review,   // diff critique
    Repair    // repair after a build/test/acceptance failure
}

public static class RouteActions
{
    public static RouteAction From(CallRole role, string? exit = null) => role switch
    {
        CallRole.Lead => RouteAction.Plan,
        CallRole.Subtask => RouteAction.Subtask,
        CallRole.Repair => RouteAction.Repair,
        _ => exit?.Trim().ToLowerInvariant() switch
        {
            "answer" => RouteAction.Answer,
            "direct" => RouteAction.Direct,
            "plan" => RouteAction.Plan,
            _ => RouteAction.Triage
        }
    };

    public static bool IsProtected(RouteAction a, MultidimensionalRoutingOptions o) =>
        ActionRoutingPolicies.For(a, o).ProtectedUnderQuotaPressure;
}
