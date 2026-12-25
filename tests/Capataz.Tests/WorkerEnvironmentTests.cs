using System.Diagnostics;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public sealed class WorkerEnvironmentTests
{
    [Fact]
    public void Removes_known_and_registered_keys_and_flags_the_worker()
    {
        // The registry is global: a name no other test uses.
        var registered = "CAPATAZ_TEST_KEY_" + Guid.NewGuid().ToString("N");
        WorkerEnvironment.Register(["", registered, registered]);

        var overrides = WorkerEnvironment.Overrides();

        foreach (var name in new[]
        {
            "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "OPENAI_API_KEY", "CODEX_API_KEY", "GEMINI_API_KEY", "GOOGLE_API_KEY",
            "OPENROUTER_API_KEY", "DEEPSEEK_API_KEY", "CEREBRAS_API_KEY", "GROQ_API_KEY", "CAPATAZ_TOKEN", registered,
        })
            Assert.Null(overrides[name]);
        Assert.Single(WorkerEnvironment.KnownKeys, k => k == registered);
        Assert.DoesNotContain("", WorkerEnvironment.KnownKeys);
        Assert.Equal("1", overrides[WorkerEnvironment.WorkerFlag]);
        Assert.DoesNotContain("GITHUB_TOKEN", overrides.Keys);
    }

    [Fact]
    public void Keep_ignores_case_and_pwd_follows_the_working_directory()
    {
        var kept = WorkerEnvironment.Overrides(keep: ["openai_api_key"], workingDirectory: "/work");
        Assert.DoesNotContain("OPENAI_API_KEY", kept.Keys);
        Assert.Null(kept["CODEX_API_KEY"]);
        Assert.Equal("/work", kept["PWD"]);

        var psi = new ProcessStartInfo();
        psi.Environment["OPENAI_API_KEY"] = "k";
        psi.Environment["CODEX_API_KEY"] = "k";
        psi.Environment["PWD"] = "/server";
        WorkerEnvironment.Apply(psi, kept);
        Assert.Equal("k", psi.Environment["OPENAI_API_KEY"]);
        Assert.False(psi.Environment.ContainsKey("CODEX_API_KEY"));
        Assert.Equal("/work", psi.Environment["PWD"]);

        WorkerEnvironment.Apply(psi, WorkerEnvironment.Overrides());
        Assert.False(psi.Environment.ContainsKey("PWD"));
    }
}
