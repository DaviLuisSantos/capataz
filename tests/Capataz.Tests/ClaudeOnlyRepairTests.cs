using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Events;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>Claude takes repair rung 1 (and rung 2 with its own model) only in the claude-only profile.</summary>
public class ClaudeOnlyRepairTests
{
    private static ModelPolicy Policy(string profile)
    {
        var options = new CapatazOptions { Profile = profile };
        return Build.ModelPolicy(null, Options.Create(options));
    }

    private static PolicyRequest Repair(int rung) =>
        new(CallRole.Repair, "job", "A", 1, rung, "claude", null, null, ["claude"], false, RouteReasons.Repair);

    [Fact]
    public async Task Rung1_uses_claude_sonnet_low_in_the_profile()
    {
        var choice = await Policy(Profiles.ClaudeOnly).ChooseAsync(Repair(1), CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.Equal(("claude", "sonnet", "low"), (choice.Route.Worker, choice.Route.Model, choice.Route.Effort));
    }

    [Fact]
    public async Task Rung2_uses_claude_opus_high_in_the_profile()
    {
        var choice = await Policy(Profiles.ClaudeOnly).ChooseAsync(Repair(2), CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.Equal(("claude", "opus", "high"), (choice.Route.Worker, choice.Route.Model, choice.Route.Effort));
    }

    [Fact]
    public async Task Rung1_stops_for_claude_outside_the_profile()
    {
        var choice = await Policy(Profiles.Multi).ChooseAsync(Repair(1), CancellationToken.None);

        Assert.False(choice.Proceed);
    }
}
