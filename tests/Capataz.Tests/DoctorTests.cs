using Capataz.Cli;
using Xunit;

namespace Capataz.Tests;

public class DoctorTests
{
    private static Capataz.Core.Config.MachineCapabilities Caps(
        bool ollama = false, bool claude = false, bool codex = false, bool gemini = false, bool openRouter = false) =>
        new(ollama, false, openRouter, null, null, new Dictionary<string, string>(), claude, codex, gemini);

    [Fact]
    public void NoProviderMessage_NothingAvailable_SaysWhatToInstall()
    {
        var text = Doctor.NoProviderMessage(Caps());

        Assert.NotNull(text);
        Assert.Contains("no provider available", text);
        Assert.Contains("claude", text);
        Assert.Contains("GEMINI_API_KEY", text);
    }

    [Fact]
    public void NoProviderMessage_OnlyOllama_SaysTheLeadNeedsAProvider()
    {
        var text = Doctor.NoProviderMessage(Caps(ollama: true));

        Assert.NotNull(text);
        Assert.Contains("lead", text);
        Assert.Contains("ollama", text);
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    public void NoProviderMessage_AnyLeadProvider_IsSilent(bool claude, bool codex, bool gemini, bool openRouter) =>
        Assert.Null(Doctor.NoProviderMessage(Caps(claude: claude, codex: codex, gemini: gemini, openRouter: openRouter)));

    [Fact]
    public void DescribeLayers_PrintsBaseAndExceptionCount()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var configPath = Path.Combine(dir, "config.json");
            File.WriteAllText(configPath, "{\"Capataz\":{\"Router\":{\"Model\":\"x\"},\"Name\":\"y\"}}");
            var writer = new StringWriter();

            Doctor.DescribeLayers(writer, configPath, buildRepoRoot: null);

            var text = writer.ToString();
            Assert.Contains("base:", text);
            Assert.Contains("(embedded)", text);
            Assert.Contains("keys set in config.json: 2", text);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void DescribeLayers_WarnsAboutLegacyKeysTheBaseListOverrides()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var basePath = Path.Combine(dir, "base.json");
            File.WriteAllText(basePath,
                "{\"Capataz\":{\"Router\":{\"Providers\":[\"gemini\"]},\"Memory\":{\"Providers\":[\"ollama\"]}}}");
            var configPath = Path.Combine(dir, "config.json");
            File.WriteAllText(configPath, new System.Text.Json.Nodes.JsonObject
            {
                ["Capataz"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["BaseConfigPath"] = basePath,
                    ["Router"] = new System.Text.Json.Nodes.JsonObject { ["Provider"] = "claude", ["Fallback"] = "codex" },
                    ["Memory"] = new System.Text.Json.Nodes.JsonObject { ["UseOllama"] = true },
                },
            }.ToJsonString());
            var writer = new StringWriter();

            Doctor.DescribeLayers(writer, configPath, buildRepoRoot: null);

            var text = writer.ToString();
            Assert.Contains("warning: Router.Provider in config.json is ignored; the base defines Router.Providers", text);
            Assert.Contains("warning: Router.Fallback in config.json is ignored; the base defines Router.Providers", text);
            Assert.Contains("warning: Memory.UseOllama in config.json is ignored; the base defines Memory.Providers", text);
            Assert.DoesNotContain("Memory.UseOpenRouter", text);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void DescribeLayers_DoesNotWarnWithoutLegacyKeys()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var basePath = Path.Combine(dir, "base.json");
            File.WriteAllText(basePath, "{\"Capataz\":{\"Router\":{\"Providers\":[\"gemini\"]}}}");
            var configPath = Path.Combine(dir, "config.json");
            File.WriteAllText(configPath,
                new System.Text.Json.Nodes.JsonObject
                {
                    ["Capataz"] = new System.Text.Json.Nodes.JsonObject { ["BaseConfigPath"] = basePath },
                }.ToJsonString());
            var writer = new StringWriter();

            Doctor.DescribeLayers(writer, configPath, buildRepoRoot: null);

            Assert.DoesNotContain("warning:", writer.ToString());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("{\"Enabled\":true,\"FreeTierOnly\":true}", "{}", "Gemini:FreeTierOnly: on")]
    [InlineData("{\"Enabled\":true}", "{\"FreeTierOnly\":true}", "Gemini:FreeTierOnly: on")]
    [InlineData("{\"Enabled\":true,\"FreeTierOnly\":false}", "{\"FreeTierOnly\":true}", "[WARN] Gemini:FreeTierOnly is off")]
    public void DescribeFreeQuotas_ReadsFreeTierFromConfigThenBase(string machineGemini, string baseGemini, string expected)
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var basePath = Path.Combine(dir, "base.json");
            File.WriteAllText(basePath, $"{{\"Capataz\":{{\"Gemini\":{baseGemini}}}}}");
            var configPath = Path.Combine(dir, "config.json");
            File.WriteAllText(configPath,
                $"{{\"Capataz\":{{\"BaseConfigPath\":{System.Text.Json.JsonSerializer.Serialize(basePath)},\"Gemini\":{machineGemini}}}}}");
            var writer = new StringWriter();

            Doctor.DescribeFreeQuotas(writer, configPath);

            Assert.Contains(expected, writer.ToString());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
