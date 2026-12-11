using Capataz.Cli;
using Xunit;

namespace Capataz.Tests;

public class DoctorTests
{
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
            Assert.Contains("exceções: 2 chaves em config.json", text);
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
            Assert.Contains("aviso: Router.Provider no config.json é ignorado; a base define Router.Providers", text);
            Assert.Contains("aviso: Router.Fallback no config.json é ignorado; a base define Router.Providers", text);
            Assert.Contains("aviso: Memory.UseOllama no config.json é ignorado; a base define Memory.Providers", text);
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

            Assert.DoesNotContain("aviso:", writer.ToString());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
