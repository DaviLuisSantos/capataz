using Capataz.Cli.Install;
using Xunit;

namespace Capataz.Tests;

public class StartupTaskTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "capataz-task");
    private static readonly string OldExe = Path.Combine(Root, "Capataz", "bin", "capataz.exe");
    private static readonly string NewExe = Path.Combine(Root, "Programs", "Capataz", "capataz.exe");

    [Fact]
    public void Retargets_the_capataz_exe_inside_the_conhost_arguments()
    {
        var action = new StartupTask.Action("conhost.exe", $"--headless \"{OldExe}\" serve");

        var updated = StartupTask.Retarget(action, NewExe);

        Assert.Equal(new StartupTask.Action("conhost.exe", $"--headless \"{NewExe}\" serve"), updated);
    }

    [Fact]
    public void Retargets_capataz_exe_run_directly_and_keeps_its_arguments()
    {
        var updated = StartupTask.Retarget(new StartupTask.Action($"\"{OldExe}\"", "serve"), NewExe);

        Assert.Equal(new StartupTask.Action(NewExe, "serve"), updated);
    }

    [Fact]
    public void Leaves_the_task_alone_when_it_already_runs_the_install_or_another_program()
    {
        Assert.Null(StartupTask.Retarget(new StartupTask.Action("conhost.exe", $"--headless \"{NewExe.ToUpperInvariant()}\" serve"), NewExe));
        Assert.Null(StartupTask.Retarget(new StartupTask.Action("notepad.exe", "capataz-desktop.exe"), NewExe));
        // A build run from a checkout is not the install folder: the task is not touched.
        Assert.Null(StartupTask.Sync(Path.Combine(Root, "repo", "bin", "capataz.exe"), Path.GetDirectoryName(NewExe)));
    }
}
