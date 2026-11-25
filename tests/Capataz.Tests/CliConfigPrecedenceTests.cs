using Capataz.Cli;
using Capataz.Core.Config;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class CliConfigPrecedenceTests
{
    private static readonly RepoConfig Repo = new("repo test", "repo build", ["codex"]);

    [Fact]
    public void Command_line_beats_repo_config()
    {
        var args = CliArgs.Parse(["run", "x", "--test", "cli test", "--build", "cli build", "--workers", "dsh,claude"]);
        var s = RunSettings.Resolve(args, Repo);

        Assert.Equal("cli test", s.TestCommand);
        Assert.Equal("cli build", s.BuildCommand);
        Assert.Equal(["dsh", "claude"], s.Workers);
    }

    [Fact]
    public void Repo_config_fills_what_the_command_line_leaves_out()
    {
        var s = RunSettings.Resolve(CliArgs.Parse(["run", "x", "--test", "cli test"]), Repo);

        Assert.Equal("cli test", s.TestCommand);
        Assert.Equal("repo build", s.BuildCommand);
        Assert.Equal(["codex"], s.Workers);
    }

    [Fact]
    public void Without_either_nothing_is_set()
    {
        var s = RunSettings.Resolve(CliArgs.Parse(["run", "x"]), null);

        Assert.Null(s.TestCommand);
        Assert.Null(s.BuildCommand);
        Assert.Null(s.Workers);
        Assert.False(s.PlanOnly);
        Assert.False(s.IncludeUncommitted);
        Assert.False(s.ForceClaude);
        Assert.Null(s.Model);
        Assert.Null(s.Effort);
    }

    [Fact]
    public void Blank_command_line_values_fall_back_to_the_repo_config()
    {
        var s = RunSettings.Resolve(CliArgs.Parse(["run", "x", "--test", "  "]), Repo);
        Assert.Equal("repo test", s.TestCommand);
    }

    [Fact]
    public void Flags_and_single_worker_are_carried()
    {
        var s = RunSettings.Resolve(CliArgs.Parse(["run", "x", "--plan-only", "--force-claude", "--include-uncommitted", "--worker", "dsh", "--base", "dev"]), null);
        Assert.True(s.PlanOnly);
        Assert.True(s.ForceClaude);
        Assert.True(s.IncludeUncommitted);
        Assert.Equal("dsh", s.SingleWorker);
        Assert.Equal("dev", s.BaseRef);
    }

    [Fact]
    public void Repo_config_is_read_from_capataz_json()
    {
        using var dir = new TempDir("capataz-cfg");
        File.WriteAllText(Path.Combine(dir.Path, ".capataz.json"),
            """{ "testCommand": "dotnet test", "buildCommand": "dotnet build", "workers": ["codex", "dsh"] }""");

        var loaded = RepoConfig.Load(dir.Path);
        var s = RunSettings.Resolve(CliArgs.Parse(["run", "x", "--build", "make"]), loaded);

        Assert.Equal("dotnet test", s.TestCommand);
        Assert.Equal("make", s.BuildCommand);
        Assert.Equal(["codex", "dsh"], s.Workers);
    }
}
