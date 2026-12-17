using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Routing;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class RoutingGenericComplexityTests
{
    private static WorkerEntry Entry(string n) => WorkerDefaults.Resolve(n, new CapatazOptions());

    private sealed class CapturingSelector : IRouteSelector
    {
        public RouteSelectionRequest? Seen;
        public Task<RouteSelectionResult> SelectAsync(RouteSelectionRequest request, CancellationToken ct)
        {
            Seen = request;
            var c = new RouteCandidate("dsh", null, null, Entry("dsh"), ModelFamilies.Of(Entry("dsh"), null));
            var ranked = new RouteScoreBreakdown(c, 1, 1, 1, 1, 0.2, 0, 0, 5, 0.9);
            return Task.FromResult(new RouteSelectionResult(true, c, "ok", [ranked], []));
        }
    }

    [Fact]
    public async Task ModelPolicy_PassesComplexityToSelector()
    {
        var options = new CapatazOptions();
        options.Router.Multidimensional.Mode = RoutingModes.Active;
        options.Router.Multidimensional.ActiveActions = ["Subtask"];
        var selector = new CapturingSelector();
        var policy = Build.ModelPolicy(options: Options.Create(options), selector: selector);
        var req = new PolicyRequest(CallRole.Subtask, "job", "A", 1, 0, "dsh", null, null,
            ["dsh", "codex", "claude"], false, RouteReasons.Plan, Complexity: "complex");
        await policy.ChooseAsync(req, CancellationToken.None);
        Assert.NotNull(selector.Seen);
        Assert.Equal("complex", selector.Seen!.Complexity);
    }
}
