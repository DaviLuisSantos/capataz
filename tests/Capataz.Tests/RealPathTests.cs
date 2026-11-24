using Capataz.Core;
using Capataz.Core.Processes;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class RealPathTests
{
    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    [Fact]
    public void Missing_path_is_returned_as_full_path()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"capataz-missing-{Guid.NewGuid():N}", "x");
        Assert.Equal(Path.GetFullPath(missing), RealPath.Resolve(missing));
    }

    [Fact]
    public void Resolution_is_idempotent_and_points_to_the_same_folder()
    {
        using var dir = new TempDir();
        var real = RealPath.Resolve(dir.Path);
        Assert.Equal(real, RealPath.Resolve(real));
        Assert.True(Directory.Exists(real));
        Assert.False(real.StartsWith(@"\\?\", StringComparison.Ordinal));

        File.WriteAllText(Path.Combine(dir.Path, "marker.txt"), "x");
        Assert.True(File.Exists(Path.Combine(real, "marker.txt")));
    }

    [Fact]
    public async Task Junctions_resolve_to_their_target()
    {
        if (!OperatingSystem.IsWindows())
            return; // Junctions are Windows-only; MSIX redirection is too.

        using var dir = new TempDir();
        var target = Directory.CreateDirectory(Path.Combine(dir.Path, "target")).FullName;
        var link = Path.Combine(dir.Path, "link");
        var mklink = await ProcessRunner.RunAsync(
            Shell.Command($"mklink /J \"{link}\" \"{target}\"", dir.Path), null, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal(0, mklink.ExitCode);

        Assert.Equal(RealPath.Resolve(target), RealPath.Resolve(link), ignoreCase: true);
        Assert.Equal(RealPath.Resolve(Path.Combine(target, "..")), RealPath.Resolve(dir.Path), ignoreCase: true);

        // DataPaths hands workers the real location, not the alias.
        var paths = new DataPaths(link);
        Assert.Equal(RealPath.Resolve(target), paths.Root, ignoreCase: true);
        Assert.StartsWith(paths.Root, paths.TaskWorktree("t1"), PathComparison);
    }
}
