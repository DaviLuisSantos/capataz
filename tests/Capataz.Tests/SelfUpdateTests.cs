using Capataz.Cli;
using Capataz.Server;
using Capataz.Tests.Support;
using Microsoft.Extensions.Hosting;

namespace Capataz.Tests;

public sealed class SelfUpdateTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("capataz-update-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Checkout(string name)
    {
        var repo = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(repo, "scripts"));
        File.WriteAllText(Path.Combine(repo, "scripts", "Update-Capataz.ps1"), "");
        return repo;
    }

    [Fact]
    public void The_target_is_the_given_checkout_found_from_a_subfolder()
    {
        var repo = Checkout("repo");
        var inside = Directory.CreateDirectory(Path.Combine(repo, "src")).FullName;

        Assert.True(Updater.TryResolve(inside, Path.Combine(_root, "install"), null, _root, out var target, out _));

        Assert.Equal(repo, target.Repo);
        Assert.Equal(Path.Combine(_root, "install"), target.InstallDir);
    }

    [Fact]
    public void A_folder_without_the_script_is_not_a_target()
    {
        Assert.False(Updater.TryResolve(_root, Path.Combine(_root, "nowhere"), null, _root, out _, out var error));

        Assert.Contains("--repo", error);
    }

    private string Package(string name, bool windows, bool withBinary = true)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        File.WriteAllText(Path.Combine(dir, windows ? "Update-Capataz.ps1" : "install.sh"), "");
        if (withBinary)
            File.WriteAllText(Path.Combine(dir, windows ? "capataz.exe" : "capataz"), "");
        return dir;
    }

    [Fact]
    public void Without_a_checkout_the_installed_windows_package_updates_itself()
    {
        var install = Package("pkg-win", windows: true);

        Assert.True(Updater.TryResolve(null, null, null, _root, out var target, out _, binaryDirectory: install, windows: true));

        Assert.True(target.IsPackage);
        Assert.Equal(install, target.InstallDir);
        Assert.Equal(Path.Combine(install, "Update-Capataz.ps1"), target.PackageScript);
        Assert.Equal("", target.Repo);
    }

    [Fact]
    public void Without_a_checkout_the_installed_linux_package_uses_install_sh()
    {
        var install = Package("pkg-linux", windows: false);

        Assert.True(Updater.TryResolve(null, install, null, _root, out var target, out _, windows: false));

        Assert.True(target.IsPackage);
        Assert.Equal(Path.Combine(install, "install.sh"), target.PackageScript);
    }

    [Fact]
    public void A_checkout_still_wins_over_the_installed_package()
    {
        var repo = Checkout("repo");
        var install = Package("pkg-both", windows: true);

        Assert.True(Updater.TryResolve(repo, install, null, _root, out var target, out _, binaryDirectory: install, windows: true));

        Assert.False(target.IsPackage);
        Assert.Equal(repo, target.Repo);
        Assert.Equal(install, target.InstallDir);
    }

    [Fact]
    public void The_running_binarys_folder_beats_what_an_old_update_recorded()
    {
        var running = Package("pkg-running", windows: true);
        var recorded = Package("pkg-recorded", windows: true);
        File.WriteAllText(Path.Combine(_root, "update.json"), $$"""{"repo":"","installDir":"{{recorded.Replace("\\", "\\\\")}}"}""");

        Assert.True(Updater.TryResolve(null, null, null, _root, out var target, out _, binaryDirectory: running, windows: true));

        Assert.Equal(running, target.InstallDir);
    }

    [Fact]
    public void A_named_install_folder_without_the_script_or_binary_is_not_replaced_by_another()
    {
        var running = Package("pkg-ok", windows: true);
        var scriptOnly = Package("pkg-no-exe", windows: true, withBinary: false);

        Assert.False(Updater.TryResolve(null, scriptOnly, null, _root, out _, out var error, binaryDirectory: running, windows: true));

        Assert.Contains("--repo", error);
    }

    [Fact]
    public void The_package_script_runs_detached_with_the_release_flags()
    {
        var win = new UpdateTarget("", @"C:\Capataz", @"C:\Capataz\Update-Capataz.ps1");
        var linux = new UpdateTarget("", "/opt/capataz", "/opt/capataz/install.sh");

        var winArgs = Updater.PackageArguments(win, @"C:\data", windows: true);
        var linuxArgs = Updater.PackageArguments(linux, "/data", windows: false);

        Assert.Contains("-Detached", winArgs);
        Assert.Contains("-FromRelease", winArgs);
        Assert.Equal(@"C:\Capataz", winArgs[winArgs.ToList().IndexOf("-InstallDir") + 1]);
        Assert.Equal("/opt/capataz/install.sh", linuxArgs[0]);
        Assert.Contains("--detached", linuxArgs);
        Assert.Equal("/opt/capataz", linuxArgs[linuxArgs.ToList().IndexOf("--install-dir") + 1]);
    }

    [Fact]
    public void Only_the_servers_own_checkout_may_be_named_over_http()
    {
        var own = Checkout("own");
        var other = Checkout("other");

        Assert.True(Updater.IsSameFolder(null, own));
        Assert.True(Updater.IsSameFolder(Path.Combine(own, "scripts"), own));
        Assert.False(Updater.IsSameFolder(other, own));
    }

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    [Fact]
    public async Task A_restart_asked_while_an_update_waits_does_not_drop_the_update()
    {
        var running = 1;
        var updated = false;
        var restarted = false;
        var restart = new ServerRestart(
            () => Volatile.Read(ref running), new FakeLifetime(), (_, _) => { Volatile.Write(ref restarted, true); return true; },
            TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10));

        Assert.Equal("waiting", restart.RequestUpdate(whenIdle: true, () => { Volatile.Write(ref updated, true); return true; }).Status);
        Assert.Equal("waiting", restart.Request(whenIdle: true).Status);
        Volatile.Write(ref running, 0);
        for (var i = 0; i < 200 && !Volatile.Read(ref updated); i++)
            await Task.Delay(10);

        Assert.True(Volatile.Read(ref updated));
        Assert.False(Volatile.Read(ref restarted));
    }
}
