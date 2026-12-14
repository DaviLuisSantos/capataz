using Capataz.Core;
using Capataz.Core.Routing;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class SingleProviderProfileTests
{
    private static CapatazOptions OnlyEnabled(string keep, bool geminiEnabled = false)
    {
        var options = new CapatazOptions { Profile = Profiles.Auto };
        options.Gemini.Enabled = geminiEnabled;
        foreach (var name in WorkerDefaults.KnownNames(options).Where(n => !string.Equals(n, keep, StringComparison.OrdinalIgnoreCase)))
            options.Workers[name] = new WorkerEntryOptions { Enabled = false };
        options.OpenCode.Enabled = false;
        if (!string.Equals(keep, "gemini", StringComparison.OrdinalIgnoreCase))
            options.Gemini.Enabled = false;
        return options;
    }

    [Fact]
    public void OnlyCodex_IsSingleProviderAndApplyActivates()
    {
        var options = OnlyEnabled("codex");
        Assert.True(Profiles.IsSingleProvider(options, out var single));
        Assert.Equal("codex", single);
        Assert.False(Profiles.IsClaudeOnly(options));
        Profiles.Apply(options);
        Assert.Equal(RoutingModes.Active, options.Router.Multidimensional.Mode);
        Assert.True(options.Router.Multidimensional.Actions["Direct"].WeighAllModels);
        Assert.True(options.Router.Multidimensional.Actions["Subtask"].WeighAllModels);
    }

    [Fact]
    public void OnlyGemini_IsSingleProvider()
    {
        var options = OnlyEnabled("gemini", geminiEnabled: true);
        Assert.True(Profiles.IsSingleProvider(options, out var single));
        Assert.Equal("gemini", single);
        Assert.False(Profiles.IsClaudeOnly(options));
    }

    [Fact]
    public void OnlyClaude_IsSingleAndClaudeOnly()
    {
        var options = OnlyEnabled("claude");
        Assert.True(Profiles.IsSingleProvider(options, out var single));
        Assert.Equal("claude", single);
        Assert.True(Profiles.IsClaudeOnly(options));
    }

    [Fact]
    public void TwoEnabled_IsNotSingleProvider()
    {
        var options = new CapatazOptions { Profile = Profiles.Auto, Gemini = new GeminiOptions { Enabled = false } };
        // Ensure claude+codex enabled, others disabled
        foreach (var name in WorkerDefaults.KnownNames(options)
                     .Where(n => !string.Equals(n, "claude", StringComparison.OrdinalIgnoreCase)
                                 && !string.Equals(n, "codex", StringComparison.OrdinalIgnoreCase)))
            options.Workers[name] = new WorkerEntryOptions { Enabled = false };
        options.OpenCode.Enabled = false;
        options.Gemini.Enabled = false;
        Assert.False(Profiles.IsSingleProvider(options, out var single));
        Assert.Null(single);
    }
}
