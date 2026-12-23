using Capataz.Cli;
using Capataz.Core.Config;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class NewProjectCommandTests
{
    [Fact]
    public async Task New_motion_writes_the_repo_config_the_contract_templates_and_gitignore()
    {
        using var root = new TempDir();
        var folder = Path.Combine(root.Path, "video");
        var commands = new List<string>();
        var project = new NewProject((program, args, cwd, _) =>
        {
            commands.Add($"{program} {string.Join(' ', args)}");
            if (program == "npx")
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, ".gitignore"), "node_modules\nout\n");
            }
            return Task.FromResult(new ProcOutput(0, false, "", ""));
        });

        Assert.Null(await project.CreateAsync("motion", NewProject.EngineOf("motion", null)!, folder, default));

        Assert.StartsWith("npx --yes hyperframes init video", commands[0]);
        Assert.Contains("--skip-skills", commands[0]);
        Assert.StartsWith("git commit", commands[^1]);
        var config = RepoConfig.Load(folder)!;
        Assert.Equal(("motion", "hyperframes"), (config.Kind, config.Engine));
        Assert.True(File.Exists(Path.Combine(folder, "DESIGN.md")));
        Assert.True(File.Exists(Path.Combine(folder, "timeline.json")));
        Assert.Equal(["node_modules", "out", ".capataz/", ".hyperframes/"], await File.ReadAllLinesAsync(Path.Combine(folder, ".gitignore")));
    }

    [Fact]
    public async Task New_refuses_a_folder_that_is_not_empty()
    {
        using var root = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(root.Path, "a.txt"), "x");
        var project = new NewProject((_, _, _, _) => throw new InvalidOperationException("nothing may run"));

        Assert.NotNull(await project.CreateAsync("document", "typst", root.Path, default));
        Assert.Equal(["a.txt"], Directory.EnumerateFileSystemEntries(root.Path).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("document", "marp", "marp")]
    [InlineData("document", "remotion", null)]
    [InlineData("code", null, null)]
    public void An_engine_belongs_to_its_kind(string kind, string? engine, string? expected) =>
        Assert.Equal(expected, NewProject.EngineOf(kind, engine));
}
