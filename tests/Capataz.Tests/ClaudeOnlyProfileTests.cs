using Capataz.Core;
using Capataz.Core.Routing;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class ClaudeOnlyProfileTests
{
    private static CapatazOptions AllOthersDisabled(string profile = Profiles.Auto)
    {
        var options = new CapatazOptions { Profile = profile };
        foreach (var name in WorkerDefaults.KnownNames(options).Where(n => n != "claude"))
            options.Workers[name] = new WorkerEntryOptions { Enabled = false };
        // OpenCode follows its own flag.
        options.OpenCode.Enabled = false;
        return options;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Profile_makes_claude_a_planned_worker_and_activates_routing(bool explicitProfile)
    {
        var options = explicitProfile ? new CapatazOptions { Profile = Profiles.ClaudeOnly } : AllOthersDisabled();
        Profiles.Apply(options);

        var claude = WorkerDefaults.Resolve("claude", options);
        Assert.False(claude.Direct);
        Assert.True(claude.CheapRepair);
        Assert.Contains("haiku", claude.Description);
        Assert.Equal(RoutingModes.Active, options.Router.Multidimensional.Mode);
        foreach (var action in new[] { "Direct", "Subtask", "Answer", "Plan" })
        {
            Assert.True(options.Router.Multidimensional.Actions[action].WeighAllEfforts);
            Assert.True(options.Router.Multidimensional.Actions[action].WeighAllModels);
        }
    }

    [Fact]
    public void Multi_or_another_enabled_worker_changes_nothing()
    {
        foreach (var options in new[] { AllOthersDisabled(Profiles.Multi), new CapatazOptions() })
        {
            Profiles.Apply(options);

            Assert.False(Profiles.IsClaudeOnly(options));
            Assert.True(WorkerDefaults.Resolve("claude", options).Direct);
            Assert.NotEqual(RoutingModes.Active, options.Router.Multidimensional.Mode);
            Assert.Empty(options.Router.Multidimensional.Actions);
        }
    }

    [Fact]
    public void Values_the_user_configured_are_kept()
    {
        var options = new CapatazOptions { Profile = Profiles.ClaudeOnly };
        options.Workers["claude"] = new WorkerEntryOptions { Direct = true, Description = "mine" };
        options.Router.Multidimensional.Actions["Plan"] = new ActionPolicyOptions { WeighAllModels = false };

        Profiles.Apply(options);

        Assert.True(options.Workers["claude"].Direct);
        Assert.Equal("mine", options.Workers["claude"].Description);
        Assert.False(options.Router.Multidimensional.Actions["Plan"].WeighAllModels);
    }
}
