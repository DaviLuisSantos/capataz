using Capataz.Cli.Install;
using Xunit;

namespace Capataz.Tests;

public class UninstallerTests
{
    private sealed class FakeEnv : IUserEnvironment
    {
        public List<string> Calls { get; } = [];
        public bool RemoveFromPath(string installDir) { Calls.Add("path:" + installDir); return true; }
        public bool RemoveUninstallEntry() { Calls.Add("uninstall"); return true; }
        public bool RemoveShortcut() { Calls.Add("shortcut"); return true; }
        public bool RemoveRunEntry() { Calls.Add("run"); return false; }
        public bool RemoveLink(string installDir) { Calls.Add("link"); return false; }
        public bool RemoveScheduledTask() { Calls.Add("task"); return true; }
    }

    [Fact]
    public void Removes_user_entries_and_schedules_folder_removal_keeping_data()
    {
        var root = Path.Combine(Path.GetTempPath(), "capataz-uninst-" + Guid.NewGuid().ToString("N"));
        var install = Path.Combine(root, "app");
        var data = Path.Combine(root, "data");
        Directory.CreateDirectory(data);
        var env = new FakeEnv();
        var started = new List<(string Exe, IReadOnlyList<string> Args)>();
        try
        {
            var plan = new Uninstaller(env, (e, a) => { started.Add((e, a)); return true; }, waitForPid: 1234)
                .Run(install, data, keepData: true);

            Assert.Equal(["PATH", "Installed apps", "shortcut", "scheduled task"], plan.Removed);
            Assert.True(plan.InstallDirScheduled);
            Assert.False(plan.DataRemoved);
            var single = Assert.Single(started);
            Assert.DoesNotContain(data, string.Join(' ', single.Args));
            Assert.Contains(install, OperatingSystem.IsWindows()
                ? File.ReadAllText(single.Args[1]) : single.Args[1]);
        }
        finally
        {
            foreach (var f in started.Where(s => s.Exe == "cmd.exe")) File.Delete(f.Args[1]);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Path_removal_touches_only_the_exact_entry()
    {
        Assert.Equal(@"C:\a;C:\b", UserEnvironment.RemovePathEntry(@"C:\a;C:\Capataz\;C:\b", @"C:\capataz"));
        Assert.Null(UserEnvironment.RemovePathEntry(@"C:\a;C:\Capataz2", @"C:\Capataz"));
    }

    // The old install (%LOCALAPPDATA%\Capataz\bin) left its folder in PATH, so `capataz` kept running the old binary.
    [Fact]
    public void Path_entry_of_the_old_install_moves_to_the_install_folder()
    {
        Assert.Equal(@"C:\a;C:\Programs\Capataz;C:\b",
            UserEnvironment.MovePathEntry(@"C:\a;C:\Old\bin\;C:\b", @"C:\old\bin", @"C:\Programs\Capataz"));
        Assert.Equal(@"C:\Programs\Capataz;C:\b",
            UserEnvironment.MovePathEntry(@"C:\Programs\Capataz;C:\Old\bin;C:\b", @"C:\Old\bin", @"C:\Programs\Capataz"));
        Assert.Null(UserEnvironment.MovePathEntry(@"C:\a;C:\Programs\Capataz", @"C:\Old\bin", @"C:\Programs\Capataz"));
    }

    [Fact]
    public void Run_entry_of_another_desktop_exe_is_pointed_at_the_installed_one()
    {
        const string exe = @"C:\Programs\Capataz\capataz-desktop.exe";
        Assert.Equal($"\"{exe}\" --tray", UserEnvironment.RetargetRunCommand(@"""C:\Old\bin\capataz-desktop.exe"" --tray", exe));
        Assert.Null(UserEnvironment.RetargetRunCommand($"\"{exe}\" --tray", exe));
        Assert.Null(UserEnvironment.RetargetRunCommand(@"""C:\Other\app.exe""", exe));
    }
}
