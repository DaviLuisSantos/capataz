using Capataz.Core;
using Capataz.Core.Config;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Capataz.Tests;

public class ConfigSchemaTests
{
    [Fact]
    public void TeamOptions_AppearInSchemaWithExpectedDefaults()
    {
        var layers = new LayerSnapshot(new(), new(), new(), new(null, null, "embedded", null));
        var fields = ConfigSchema.Describe(layers, new ConfigurationBuilder().Build())
            .ToDictionary(field => field.Path);

        Assert.Equal("automatic", fields["Swarm.Approval"].Default!.GetValue<string>());
        Assert.Equal(new[] { "automatic", "staged" }, fields["Swarm.Approval"].Choices);
        Assert.Equal(8L, fields["Swarm.MaxMembers"].Default!.GetValue<long>());
        Assert.Equal(0L, fields["Swarm.MemberMaxDepth"].Default!.GetValue<long>());
        Assert.True(fields["Swarm.SlashCommand"].Default!.GetValue<bool>());
        Assert.False(fields["Swarm.MailboxEnabled"].Default!.GetValue<bool>());
        Assert.Equal(3L, fields["Swarm.MaxReviewRounds"].Default!.GetValue<long>());
    }

    [Fact]
    public void SwarmOptions_Has_Expected_Properties_With_Defaults()
    {
        // Arrange - verify SwarmOptions has the properties defined in the task
        var swarm = new SwarmOptions();

        // Act & Assert - verify all properties from Task 1.1 exist with expected defaults
        Assert.Equal("off", swarm.Mode);
        Assert.Equal(4, swarm.MaxImplementers);
        Assert.Equal(3, swarm.Explorers);
        Assert.Equal(1.5, swarm.MinSpeedup);
        Assert.Equal(3, swarm.MaxAmendments);
        Assert.Equal(8, swarm.MaxAddedSubtasks);
        Assert.False(swarm.PartialDelivery);
    }

    [Fact]
    public void SwarmProperty_Exists_On_CapatazOptions()
    {
        // Arrange
        var options = new CapatazOptions();

        // Assert
        var prop = typeof(CapatazOptions).GetProperty("Swarm");
        Assert.NotNull(prop);
        Assert.Equal(typeof(SwarmOptions), prop.PropertyType);
    }
}
