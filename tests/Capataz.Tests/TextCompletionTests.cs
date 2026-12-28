using Capataz.Core.Completions;
using Capataz.Server;
using Capataz.Tests.Support;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

public class TextCompletionTests
{
    [Fact]
    public async Task Every_provider_and_configured_acp_agent_is_found_by_name()
    {
        // Without it the services open the real data directory of this machine.
        using var data = new TempDir("capataz-completions");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Capataz:DataDirectory"] = data.Path,
            ["Capataz:AcpWorkers:my-agent:Executable"] = "my-agent",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCapataz(configuration);
        await using var provider = services.BuildServiceProvider();

        var registry = provider.GetRequiredService<TextCompletionRegistry>();

        Assert.All(["claude", "codex", "dsh", "ollama", "gemini", "openrouter", "cerebras", "groq", "nvidia", "my-agent"],
            name => Assert.Equal(name, registry.Find(name.ToUpperInvariant())?.Name));
        Assert.Null(registry.Find("unknown"));
    }

    [Fact]
    public void Cli_arguments_are_read_only()
    {
        Assert.Equal(
            ["-p", "--output-format", "json", "--model", "haiku", "--json-schema", "{}", "--tools", "", "--safe-mode", "--no-session-persistence"],
            ClaudeCompletion.Arguments("{}", "haiku"));
        Assert.Equal(
            ["exec", "--json", "-s", "read-only", "--skip-git-repo-check", "--ephemeral", "--output-schema", "s.json", "-o", "o.json", "-C", "repo", "-"],
            CodexCompletion.Arguments("s.json", "o.json", "repo", null));
        Assert.Equal(
            ["--profile", "headless", "--json", "--permission-mode", "read-only", "--approval-policy", "never", "-"],
            DshCompletion.Arguments());
        Assert.Equal(
            ["--profile", "headless", "--patch", "p.yml", "--json", "--permission-mode", "read-only", "--approval-policy", "never", "-"],
            DshCompletion.Arguments("p.yml"));
    }

    [Theory]
    [InlineData("""{"type":"result","structured_output":{"a":1},"usage":{"output_tokens":5},"total_cost_usd":0.5}""", 0, """{"a":1}""", null)]
    [InlineData("""{"type":"result","result":"```json\n{\"a\":1}\n```","usage":{"output_tokens":5},"total_cost_usd":0.5}""", 0, """{"a":1}""", null)]
    [InlineData("""{"type":"result","is_error":true,"usage":{"output_tokens":5},"total_cost_usd":0.5}""", 1, null, "call failed (exit 1)")]
    public void Claude_envelope_gives_the_json_and_keeps_the_usage_of_a_failure(string output, int exitCode, string? json, string? error)
    {
        var result = ClaudeCompletion.Parse(output, exitCode, "haiku", 10);

        Assert.Equal(error is null, result.Success);
        Assert.Equal(json, result.Json);
        Assert.Equal(error, result.Error);
        Assert.Equal(5, result.Usage!.OutputTokens);
        Assert.Equal(0.5m, result.CostUsd);
    }
}
