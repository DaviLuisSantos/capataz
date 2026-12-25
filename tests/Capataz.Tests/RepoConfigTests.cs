using Capataz.Core.Config;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class RepoConfigTests
{
    [Fact]
    public void Missing_file_returns_null()
    {
        using var dir = new TempDir();
        Assert.Null(RepoConfig.Load(dir.Path));
    }

    [Fact]
    public void Loads_camel_case_fields()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, ".capataz.json"),
            """{"testCommand":"dotnet test","buildCommand":"dotnet build","workers":["codex","dsh"]}""");
        var cfg = RepoConfig.Load(dir.Path);
        Assert.NotNull(cfg);
        Assert.Equal("dotnet test", cfg.TestCommand);
        Assert.Equal("dotnet build", cfg.BuildCommand);
        Assert.Equal(["codex", "dsh"], cfg.Workers);
    }

    [Fact]
    public void Partial_file_leaves_other_fields_null()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, ".capataz.json"), """{"testCommand":"make test"}""");
        var cfg = RepoConfig.Load(dir.Path);
        Assert.NotNull(cfg);
        Assert.Equal("make test", cfg.TestCommand);
        Assert.Null(cfg.BuildCommand);
        Assert.Null(cfg.Workers);
        Assert.Null(cfg.Hooks);
        Assert.Null(cfg.PreviewCommand);
        Assert.Null(cfg.PreviewUrl);
        Assert.Null(cfg.VisualChecks);
    }

    [Fact]
    public void Loads_hooks_and_visual_checks()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, ".capataz.json"),
            """{"hooks":{"preVerify":[{"command":"npm","args":["run","lint"],"timeoutSeconds":30}]},"previewCommand":"npm run dev -- --port {port}","previewUrl":"http://localhost:{port}","visualChecks":[{"path":"/a","width":390},{}]}""");
        var cfg = RepoConfig.Load(dir.Path);
        Assert.NotNull(cfg);
        var hook = Assert.Single(cfg.Hooks!.PreVerify!);
        Assert.Equal(("npm", 30), (hook.Command, hook.TimeoutSeconds));
        Assert.Equal(["run", "lint"], hook.Args);
        Assert.Null(cfg.Hooks.PostMerge);
        Assert.Equal("http://localhost:{port}", cfg.PreviewUrl);
        Assert.Equal([new VisualCheck("/a", 390), new VisualCheck()], cfg.VisualChecks);
    }

    [Fact]
    public void Invalid_json_throws_InvalidDataException()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, ".capataz.json"), "{ not json");
        var ex = Assert.Throws<InvalidDataException>(() => RepoConfig.Load(dir.Path));
        Assert.Contains(".capataz.json", ex.Message);
    }
}
