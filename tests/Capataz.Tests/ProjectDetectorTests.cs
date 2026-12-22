using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Git;
using Capataz.Core.Projects;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class ProjectDetectorTests
{
    private static DetectedCommands? DetectWith(params (string Path, string Content)[] files)
    {
        using var dir = new TempDir("capataz-detect");
        foreach (var (path, content) in files)
        {
            var full = Path.Combine(dir.Path, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        return ProjectDetector.Detect(dir.Path);
    }

    [Fact]
    public void DotNet_solution_or_project()
    {
        Assert.Equal(new DetectedCommands("dotnet", "dotnet build", "dotnet test"), DetectWith(("App.slnx", "<Solution />")));
        Assert.Equal(new DetectedCommands("dotnet", "dotnet build", "dotnet test"), DetectWith(("App.csproj", "<Project />")));
        // Several solutions: dotnet refuses the bare folder, so the first one is named.
        Assert.Equal(new DetectedCommands("dotnet", "dotnet build A.sln", "dotnet test A.sln"),
            DetectWith(("B.sln", ""), ("A.sln", "")));
    }

    [Fact]
    public void Node_uses_only_scripts_that_exist_and_ignores_the_npm_init_test()
    {
        Assert.Equal(new DetectedCommands("node", "npm run build", "npm test"),
            DetectWith(("package.json", """{ "scripts": { "build": "vite build", "test": "vitest run" } }""")));
        Assert.Equal(new DetectedCommands("node", null, null),
            DetectWith(("package.json", """{ "scripts": { "test": "echo \"Error: no test specified\" && exit 1" } }""")));
        Assert.Equal(new DetectedCommands("node", null, null), DetectWith(("package.json", "{ not json")));
    }

    [Fact]
    public void Python_rust_and_go()
    {
        Assert.Equal(new DetectedCommands("python", null, "pytest"), DetectWith(("pyproject.toml", "[project]")));
        Assert.Equal(new DetectedCommands("python", null, "pytest"), DetectWith(("tests/test_a.py", "")));
        Assert.Equal(new DetectedCommands("rust", "cargo build", "cargo test"), DetectWith(("Cargo.toml", "[package]")));
        Assert.Equal(new DetectedCommands("go", "go build ./...", "go test ./..."), DetectWith(("go.mod", "module x")));
    }

    [Fact]
    public void Nothing_recognisable_is_null()
    {
        Assert.Null(DetectWith(("README.md", "# hi")));
    }

    [Fact]
    public async Task Store_precedence_is_config_then_saved_then_detected_and_detection_is_saved()
    {
        using var data = new TempDir("capataz-ui");
        using var repo = await TempGitRepo.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "go.mod"), "module x");
        var store = new ProjectStore(new DataPaths(data.Path), new WorktreeManager(new GitClient(), Build.Reaper()));

        var detected = await store.GetProjectAsync(repo.Path, default);
        Assert.Equal(CommandSources.Detected, detected.CommandSource);
        Assert.Equal("go test ./...", detected.TestCommand);
        Assert.True(detected.Configured);

        // The detection was saved: a new store (a new visit) reads it back as saved.
        var again = await new ProjectStore(new DataPaths(data.Path), new WorktreeManager(new GitClient(), Build.Reaper())).GetProjectAsync(repo.Path, default);
        Assert.Equal((CommandSources.Saved, "go test ./..."), (again.CommandSource, again.TestCommand));

        // What the user saves beats the detection.
        await store.SaveCommandsAsync(detected.Path, "make test", null);
        Assert.Equal("make test", (await store.GetProjectAsync(repo.Path, default)).TestCommand);

        // .capataz.json beats everything.
        await File.WriteAllTextAsync(Path.Combine(repo.Path, ".capataz.json"), """{ "testCommand": "repo test" }""");
        var config = await store.GetProjectAsync(repo.Path, default);
        Assert.Equal((CommandSources.Config, "repo test"), (config.CommandSource, config.TestCommand));
    }

    [Fact]
    public async Task Store_reports_none_when_nothing_is_detected()
    {
        using var data = new TempDir("capataz-ui");
        using var repo = await TempGitRepo.CreateAsync();
        var info = await new ProjectStore(new DataPaths(data.Path), new WorktreeManager(new GitClient(), Build.Reaper())).GetProjectAsync(repo.Path, default);
        Assert.Equal(CommandSources.None, info.CommandSource);
        Assert.False(info.Configured);
    }

    [Fact]
    public void Cli_detects_only_when_neither_the_command_line_nor_capataz_json_gives_a_command()
    {
        using var dir = new TempDir("capataz-detect");
        File.WriteAllText(Path.Combine(dir.Path, "Cargo.toml"), "[package]");

        var detected = RunSettings.Resolve(CliArgs.Parse(["run", "x"]), null, dir.Path);
        Assert.Equal(("rust", "cargo test", "cargo build"), (detected.DetectedKind, detected.TestCommand, detected.BuildCommand));

        var cli = RunSettings.Resolve(CliArgs.Parse(["run", "x", "--test", "my test"]), null, dir.Path);
        Assert.Equal(("my test", (string?)null, (string?)null), (cli.TestCommand, cli.BuildCommand, cli.DetectedKind));
    }

    [Fact]
    public void Cli_skip_plan_flag()
    {
        Assert.True(RunSettings.Resolve(CliArgs.Parse(["run", "x", "--skip-plan"]), null).SkipPlan);
        Assert.False(RunSettings.Resolve(CliArgs.Parse(["run", "x"]), null).SkipPlan);
        Assert.NotNull(CliArgs.Parse(["list", "--skip-plan"]).Error);
    }
}
