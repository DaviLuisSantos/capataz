using Capataz.Core.Verification;

namespace Capataz.Tests;

public class DependencyInstallTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("capataz-install-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Touch(string relative)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
    }

    [Theory]
    [InlineData("package-lock.json", "npm ci")]
    [InlineData("pnpm-lock.yaml", "pnpm install")]
    [InlineData("yarn.lock", "yarn install")]
    public void RootLockfile_InstallsWithItsTool(string lockfile, string expected)
    {
        Touch(lockfile);
        Touch("web/package-lock.json");

        var step = Assert.Single(DependencyInstall.Plan(_root, "npm test"));

        Assert.Equal("", step.Directory);
        Assert.StartsWith(expected, step.Command);
    }

    [Fact]
    public void NoRootLockfile_InstallsInSubfolders_SkippingNodeModules()
    {
        Touch("web/package-lock.json");
        Touch("node_modules/pkg/package-lock.json");

        var step = Assert.Single(DependencyInstall.Plan(_root, "cd web && npm test"));

        Assert.Equal("web", step.Directory);
    }

    [Fact]
    public void PlanSteps_NamesTheLockfileOfEachFolder()
    {
        Touch("web/pnpm-lock.yaml");
        Touch("api/package-lock.json");

        var steps = DependencyInstall.PlanSteps(_root, "npm test");

        Assert.Equal(["api", "web"], steps.Select(s => s.Directory));
        Assert.Equal(["package-lock.json", "pnpm-lock.yaml"], steps.Select(s => s.Lockfile));
    }

    [Fact]
    public void Stamp_SkipsTheInstallOnlyWhileLockfileCommandAndNodeModulesAreTheSame()
    {
        File.WriteAllText(Path.Combine(_root, "package-lock.json"), "one");
        var step = Assert.Single(DependencyInstall.PlanSteps(_root, "npm test"));

        Assert.False(DependencyInstall.IsUpToDate(_root, step));

        Directory.CreateDirectory(Path.Combine(_root, "node_modules"));
        DependencyInstall.WriteStamp(_root, step);
        Assert.True(DependencyInstall.IsUpToDate(_root, step));

        File.WriteAllText(Path.Combine(_root, "package-lock.json"), "two");
        Assert.False(DependencyInstall.IsUpToDate(_root, step));

        File.WriteAllText(Path.Combine(_root, "package-lock.json"), "one");
        Assert.True(DependencyInstall.IsUpToDate(_root, step));
        Assert.False(DependencyInstall.IsUpToDate(_root, step with { Command = "npm ci --other" }));

        DependencyInstall.ClearStamp(_root, step);
        Assert.False(DependencyInstall.IsUpToDate(_root, step));

        DependencyInstall.WriteStamp(_root, step);
        Directory.Delete(Path.Combine(_root, "node_modules"));
        Assert.False(DependencyInstall.IsUpToDate(_root, step));
    }

    [Theory]
    [InlineData("dotnet test")]
    [InlineData("npm ci && npm test")]
    [InlineData("cd web && npm install && npm test")]
    [InlineData("pnpm i && pnpm test")]
    public void NothingToDo_WhenCommandDoesNotUseNodeOrAlreadyInstalls(string command)
    {
        Touch("package-lock.json");

        Assert.Empty(DependencyInstall.Plan(_root, command));
    }
}
