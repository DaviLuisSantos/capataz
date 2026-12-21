using Capataz.Core;
using Capataz.Core.Memory;

namespace Capataz.Tests;

public class ContractsV2Tests
{
    private static RepoMemoryItem Item(string polarity, string text) =>
        new("repo", polarity, text, [], "job", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    [Fact]
    public void Render_EmptyIsNull() => Assert.Null(RepoMemoryFormat.Render([]));

    [Fact]
    public void Render_UsesPolarityLabels()
    {
        var text = RepoMemoryFormat.Render([Item("negative", "nao mexa em X"), Item("positive", "testes rodam com Y")]);
        Assert.Equal("- evite: nao mexa em X\n- confirmado: testes rodam com Y", text);
    }

    [Fact]
    public void Defaults_AreOn()
    {
        var o = new CapatazOptions();
        Assert.True(o.FastGate);
        Assert.True(o.PrewarmOnPlan);
        Assert.Equal("auto", o.Mergiraf);
        Assert.True(o.Memory.Enabled);
        Assert.Equal(3, o.Memory.MaxItems);
        Assert.Equal(60, o.Memory.TtlDays);
        Assert.Equal(2000, o.Memory.MaxChars);
        Assert.Equal(0, o.Memory.HoldoutPercent);
        Assert.Empty(o.Memory.LocalOnlyRepos);
        Assert.True(o.Lead.StablePrefix);
        var p = new AntigravityProfileOptions();
        Assert.Null(p.CheapRepair);
        Assert.Null(p.AnswersInPlace);
        Assert.Null(p.MaxContextTokens);
    }
}
