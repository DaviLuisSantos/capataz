using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Routing;

namespace Capataz.Tests;

public class RoutingActionPolicyTests
{
    [Theory]
    [InlineData(RouteAction.Triage, "none", false, false, false)]
    [InlineData(RouteAction.Direct, "low", false, false, false)]
    [InlineData(RouteAction.Subtask, "medium", false, false, false)]
    [InlineData(RouteAction.Plan, "medium", true, false, false)]
    [InlineData(RouteAction.Review, "medium", true, true, false)]
    [InlineData(RouteAction.Repair, "medium", true, false, true)]
    public void Defaults_per_action(RouteAction action, string effort, bool prot, bool distinct, bool escalate)
    {
        var p = ActionRoutingPolicies.For(action, new MultidimensionalRoutingOptions());
        Assert.Equal(effort, p.DefaultEffort);
        Assert.Equal(prot, p.ProtectedUnderQuotaPressure);
        Assert.Equal(distinct, p.RequireDistinctFamilyFromAuthor);
        Assert.Equal(escalate, p.EscalateEffortBeforeFamily);
    }

    [Fact]
    public void Options_override_the_defaults()
    {
        var o = new MultidimensionalRoutingOptions();
        o.Actions["Direct"] = new ActionPolicyOptions { DefaultEffort = "high", Protected = true, MinQualityFloor = 0.4 };
        var p = ActionRoutingPolicies.For(RouteAction.Direct, o);
        Assert.Equal("high", p.DefaultEffort);
        Assert.True(p.ProtectedUnderQuotaPressure);
        Assert.Equal(0.4, p.MinQualityFloor);
        Assert.True(RouteActions.IsProtected(RouteAction.Direct, o));
        Assert.Equal("medium", ActionRoutingPolicies.For(RouteAction.Plan, o).DefaultEffort);
    }

    [Theory]
    [InlineData(CallRole.Route, null, RouteAction.Triage)]
    [InlineData(CallRole.Route, "answer", RouteAction.Answer)]
    [InlineData(CallRole.Route, "Direct", RouteAction.Direct)]
    [InlineData(CallRole.Route, "plan", RouteAction.Plan)]
    [InlineData(CallRole.Lead, null, RouteAction.Plan)]
    [InlineData(CallRole.Subtask, null, RouteAction.Subtask)]
    [InlineData(CallRole.Repair, null, RouteAction.Repair)]
    public void From_maps_role_and_exit(CallRole role, string? exit, RouteAction expected) =>
        Assert.Equal(expected, RouteActions.From(role, exit));

    [Fact]
    public void IsActiveFor_follows_mode_and_action_list()
    {
        var o = new MultidimensionalRoutingOptions();
        Assert.False(o.IsActiveFor(RouteAction.Direct));
        o.Mode = "shadow";
        Assert.False(o.IsActiveFor(RouteAction.Direct));
        o.Mode = "active";
        Assert.True(o.IsActiveFor(RouteAction.Direct));
        o.ActiveActions = ["Plan"];
        Assert.False(o.IsActiveFor(RouteAction.Direct));
        Assert.True(o.IsActiveFor(RouteAction.Plan));
    }
}
