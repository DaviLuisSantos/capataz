using Capataz.Cli;
using Capataz.Core.Kinds.Engines;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public sealed class NewProjectTests
{
    [Fact]
    public async Task Hyperframes_skips_skills_by_default_and_omits_flag_when_install_skills_is_true()
    {
        using var root = new TempDir();

        var defaultFolder = Path.Combine(root.Path, "video-default");
        var defaultCommands = new List<(string Program, string[] Args, string Cwd)>();
        var defaultProject = new NewProject((program, args, cwd, _) =>
        {
            defaultCommands.Add((program, [.. args], cwd));
            if (program == "npx")
                Directory.CreateDirectory(defaultFolder);
            return Task.FromResult(new ProcOutput(0, false, "", ""));
        });

        Assert.Null(await defaultProject.CreateAsync(JobKinds.Motion, HyperFramesEngine.EngineName, defaultFolder, CancellationToken.None));
        var defaultNpx = Assert.Single(defaultCommands, c => c.Program == "npx");
        Assert.Contains("--skip-skills", defaultNpx.Args);

        var skillsFolder = Path.Combine(root.Path, "video-skills");
        var skillsCommands = new List<(string Program, string[] Args, string Cwd)>();
        var skillsProject = new NewProject((program, args, cwd, _) =>
        {
            skillsCommands.Add((program, [.. args], cwd));
            if (program == "npx")
                Directory.CreateDirectory(skillsFolder);
            return Task.FromResult(new ProcOutput(0, false, "", ""));
        });

        Assert.Null(await skillsProject.CreateAsync(JobKinds.Motion, HyperFramesEngine.EngineName, skillsFolder, CancellationToken.None, installSkills: true));
        var skillsNpx = Assert.Single(skillsCommands, c => c.Program == "npx");
        Assert.DoesNotContain("--skip-skills", skillsNpx.Args);
        Assert.Contains("hyperframes", skillsNpx.Args);
    }

    [Fact]
    public async Task Remotion_runs_skills_add_only_when_install_skills_is_true()
    {
        using var root = new TempDir();

        var defaultFolder = Path.Combine(root.Path, "remotion-default");
        var defaultCommands = new List<(string Program, string[] Args, string Cwd)>();
        var defaultProject = new NewProject((program, args, cwd, _) =>
        {
            defaultCommands.Add((program, [.. args], cwd));
            if (program == "npx")
                Directory.CreateDirectory(defaultFolder);
            return Task.FromResult(new ProcOutput(0, false, "", ""));
        });

        Assert.Null(await defaultProject.CreateAsync(JobKinds.Motion, RemotionEngine.EngineName, defaultFolder, CancellationToken.None));
        var defaultNpx = Assert.Single(defaultCommands, c => c.Program == "npx");
        Assert.Contains("create-video@latest", defaultNpx.Args);

        var skillsFolder = Path.Combine(root.Path, "remotion-skills");
        var skillsCommands = new List<(string Program, string[] Args, string Cwd)>();
        var skillsProject = new NewProject((program, args, cwd, _) =>
        {
            skillsCommands.Add((program, [.. args], cwd));
            if (program == "npx" && args.Contains("create-video@latest"))
                Directory.CreateDirectory(skillsFolder);
            return Task.FromResult(new ProcOutput(0, false, "", ""));
        });

        Assert.Null(await skillsProject.CreateAsync(JobKinds.Motion, RemotionEngine.EngineName, skillsFolder, CancellationToken.None, installSkills: true));
        var npxCalls = skillsCommands.Where(c => c.Program == "npx").ToList();
        Assert.Equal(2, npxCalls.Count);
        Assert.Contains("create-video@latest", npxCalls[0].Args);
        Assert.Equal(["--yes", "remotion", "skills", "add"], npxCalls[1].Args);
        Assert.Equal(Path.GetFullPath(skillsFolder), Path.GetFullPath(npxCalls[1].Cwd));
    }

    [Fact]
    public async Task Three_declares_the_3d_packages_in_the_version_of_remotion()
    {
        using var root = new TempDir();
        var folder = Path.Combine(root.Path, "video-3d");
        var project = new NewProject((program, _, _, _) =>
        {
            if (program == "npx")
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "package.json"), """{"name":"video-3d","dependencies":{"remotion":"4.0.552"}}""");
            }
            return Task.FromResult(new ProcOutput(0, false, "", ""));
        });

        Assert.Equal(RemotionEngine.EngineName, NewProject.EngineOf(JobKinds.Motion, null, three: true));
        Assert.False(NewProject.Accepts(JobKinds.Motion, HyperFramesEngine.EngineName, three: true));
        Assert.Null(await project.CreateAsync(JobKinds.Motion, RemotionEngine.EngineName, folder, CancellationToken.None, three: true));

        var package = await File.ReadAllTextAsync(Path.Combine(folder, "package.json"));
        Assert.Contains("\"@remotion/three\": \"4.0.552\"", package);
        Assert.Contains("\"@react-three/fiber\"", package);
    }

    [Fact]
    public async Task Install_skills_flag_applies_only_to_new_and_does_not_invoke_npx_for_non_motion_kinds()
    {
        var ok = CliArgs.Parse(["new", "motion", "demo", "--install-skills"]);
        Assert.Null(ok.Error);
        Assert.True(ok.Has("install-skills"));

        var rejected = CliArgs.Parse(["run", "do work", "--install-skills"]);
        Assert.NotNull(rejected.Error);

        using var root = new TempDir();
        var docFolder = Path.Combine(root.Path, "doc-demo");
        var programs = new List<string>();
        var project = new NewProject((program, _, _, _) =>
        {
            programs.Add(program);
            return Task.FromResult(new ProcOutput(0, false, "", ""));
        });

        Assert.Null(await project.CreateAsync(JobKinds.Document, TypstEngine.EngineName, docFolder, CancellationToken.None, installSkills: true));
        Assert.DoesNotContain("npx", programs);
    }
}
