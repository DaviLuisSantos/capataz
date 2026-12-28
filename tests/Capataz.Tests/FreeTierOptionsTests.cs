using Capataz.Core;
using Microsoft.Extensions.Configuration;

namespace Capataz.Tests;

/// <summary>FF-T01: free-tier options on <see cref="CapatazOptions"/> and the project policy in <c>config/base.json</c>.</summary>
public class FreeTierOptionsTests
{
    private static string BasePath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Capataz.sln")))
            dir = dir.Parent;
        Assert.True(dir is not null, "Capataz.sln not found above the test directory.");
        return Path.Combine(dir!.FullName, "config", "base.json");
    }

    private static CapatazOptions BindBase()
    {
        var configuration = new ConfigurationBuilder().AddJsonFile(BasePath(), optional: false).Build();
        return configuration.GetSection(CapatazOptions.Section).Get<CapatazOptions>() ?? new CapatazOptions();
    }

    [Fact]
    public void Base_config_binds_gemini_free_tier_and_conservative_openrouter_limit()
    {
        var options = BindBase();

        Assert.True(options.Gemini.FreeTierOnly);
        Assert.Equal("gemini-4-hydrogen", options.Gemini.Model);
        Assert.Equal("gemini-3.5-flash-lite", options.Gemini.RouterModel);
        Assert.Equal(50, options.OpenRouter.DailyFreeLimit);
        Assert.True(options.FreeCalls.Enabled);
        Assert.True(options.FreeCalls.CollectTelemetry);
        Assert.Equal(80, options.FreeCalls.ReservePercent);
        Assert.Equal(3, options.FreeCalls.UnknownLimit);
        Assert.Contains("google/gemma-4-31b-it:free", options.OpenRouter.Models);
    }

    [Fact]
    public void GeminiOptions_FreeModels_includes_free_tier_families_and_excludes_paid_only()
    {
        var options = new GeminiOptions();

        Assert.Contains("gemini-4-hydrogen", options.FreeModels);
        Assert.Contains("gemini-3.5-flash-lite", options.FreeModels);
        Assert.DoesNotContain("gemini-4-carbon", options.FreeModels);
        Assert.DoesNotContain("gemini-4-neon", options.FreeModels);
    }
}
