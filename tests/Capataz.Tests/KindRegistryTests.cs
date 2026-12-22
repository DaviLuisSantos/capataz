using Capataz.Core.Config;
using Capataz.Core.Kinds;

namespace Capataz.Tests;

public sealed class KindRegistryTests
{
    private readonly KindRegistry _registry = new();

    [Fact]
    public void Code_kind_has_no_rules_no_outputs_and_no_checks()
    {
        var kind = _registry.Resolve("code", null);

        Assert.Equal("code", kind.Name);
        Assert.Null(kind.LeadRules);
        Assert.Null(kind.WorkerRules);
        Assert.Null(kind.VisualRubric);
        Assert.Empty(kind.ContractFiles);
        Assert.Empty(kind.Outputs);
        Assert.Empty(kind.Checks);
        Assert.False(kind.RequiresContract);
    }

    [Fact]
    public void Repo_config_outputs_replace_the_kind_defaults()
    {
        var repo = new RepoConfig(null, null, null,
            Outputs: [new RepoOutput("out/*.mp4"), new RepoOutput("frames/**/*.png", "preview")]);

        var kind = _registry.Resolve("motion", repo);

        Assert.Equal([new OutputSpec("out/*.mp4", "final"), new OutputSpec("frames/**/*.png", "preview")], kind.Outputs);
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("out/../../x")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\temp\\*")]
    public void An_output_glob_that_leaves_the_root_is_rejected(string glob)
    {
        var repo = new RepoConfig(null, null, null, Outputs: [new RepoOutput(glob)]);

        var error = Assert.Throws<InvalidDataException>(() => _registry.Resolve("code", repo));

        Assert.Contains(glob, error.Message);
    }
}
