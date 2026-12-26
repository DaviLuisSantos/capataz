using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Jobs;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class TeamProfileResolverTests
{
    [Fact]
    public void Members_inherit_the_lead_snapshot_and_role_denials_win()
    {
        var options = new CapatazOptions();
        options.Team.Profiles["dev"] = new("dev", TeamModes.Captain, Members: [new("author", "developer")]);
        options.Team.ToolPolicies["developer"] = new(["read", "write"], ["write"]);
        var profile = new TeamProfileResolver(Options.Create(options)).Resolve("dev", new("codex", "model", "high", "dsh"), null);
        var member = Assert.Single(profile.Members!);
        Assert.Equal("codex", member.Worker);
        Assert.Equal("model", member.Model);
        Assert.Equal("high", member.Effort);
        Assert.Equal("dsh", member.Fallback);
        Assert.True(new ToolPolicy(member.AllowedTools, member.DeniedTools).Allows("read"));
        Assert.False(new ToolPolicy(member.AllowedTools, member.DeniedTools).Allows("write"));
    }

    [Fact]
    public void Repository_overrides_merge_members_without_losing_global_defaults()
    {
        var options = new CapatazOptions();
        options.Team.Profiles["dev"] = new("dev", TeamModes.Captain, "staged",
            [new("author", "developer", Worker: "codex", Model: "global"), new("reviewer", "reviewer")]);
        var repoTeam = new TeamOptions();
        repoTeam.Profiles["dev"] = new("dev", TeamModes.Seed, Members: [new("author", "developer", Model: "local")]);
        var repo = new RepoConfig(null, null, null, Team: repoTeam);
        var result = new TeamProfileResolver(Options.Create(options)).Resolve("dev", new("dsh", "lead"), repo);
        Assert.Equal(TeamModes.Seed, result.Mode);
        Assert.Equal("staged", result.Approval);
        Assert.Equal(2, result.Members!.Count);
        Assert.Equal("local", result.Members[0].Model);
        Assert.Equal("codex", result.Members[0].Worker);
        Assert.Equal("dsh", result.Members[1].Worker);
    }
}
