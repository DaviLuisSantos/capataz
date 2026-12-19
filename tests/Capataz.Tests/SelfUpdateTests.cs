using Capataz.Cli;
using Capataz.Cli.Install;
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

        Assert.True(Updater.TryResolve(inside, Path.Combine(_root, "install"), null, _root, out var target, out _, windows: true));

        Assert.Equal(repo, target.Repo);
        Assert.Equal(Path.Combine(_root, "install"), target.InstallDir);
    }

    [Fact]
    public void A_folder_without_the_script_is_not_a_target()
    {
        Assert.False(Updater.TryResolve(_root, Path.Combine(_root, "nowhere"), null, _root, out _, out var error, windows: true));

        Assert.Contains("--repo", error);
    }

    private string Package(string name, bool windows, bool withBinary = true)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        if (withBinary)
            File.WriteAllText(Path.Combine(dir, windows ? "capataz.exe" : "capataz"), "");
        return dir;
    }

    [Fact]
    public void Without_a_checkout_the_installed_package_updates_itself()
    {
        var install = Package("pkg-win", windows: true);

        Assert.True(Updater.TryResolve(null, null, null, _root, out var target, out _, binaryDirectory: install, windows: true));

        Assert.True(target.IsPackage);
        Assert.Equal(install, target.InstallDir);
        Assert.Equal(Path.Combine(install, "capataz.exe"), target.PackageExe);
        Assert.Equal("", target.Repo);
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
    public void Off_windows_a_checkout_does_not_take_over_the_installed_package()
    {
        var repo = Checkout("repo-linux");
        var install = Package("pkg-linux", windows: false);

        Assert.True(Updater.TryResolve(repo, null, repo, _root, out var target, out _, binaryDirectory: install, windows: false));

        Assert.True(target.IsPackage);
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
    public void A_named_install_folder_without_the_binary_is_not_replaced_by_another()
    {
        var running = Package("pkg-ok", windows: true);
        var empty = Package("pkg-no-exe", windows: true, withBinary: false);

        Assert.False(Updater.TryResolve(null, empty, null, _root, out _, out var error, binaryDirectory: running, windows: true));

        Assert.Contains("--repo", error);
    }

    [Fact]
    public void The_copied_executable_applies_the_update_detached()
    {
        var request = new UpdateRequest(@"C:\Capataz", @"C:\data", "http://127.0.0.1:5317", "stable", "1.2.0", Rollback: false, Force: true, PackageFile: null);

        var args = UpdateApplier.Arguments(request);

        Assert.Equal(["update", "--apply-detached"], args.Take(2));
        Assert.Equal(@"C:\Capataz", args[args.ToList().IndexOf("--install-dir") + 1]);
        Assert.Equal("stable", args[args.ToList().IndexOf("--channel") + 1]);
        Assert.Equal("1.2.0", args[args.ToList().IndexOf("--version") + 1]);
        Assert.Contains("--force", args);
        Assert.DoesNotContain("--rollback", args);
    }

    [Fact]
    public async Task Already_on_the_newest_release_stops_nothing()
    {
        const string json = """[{"tag_name":"v1.0.0","draft":false,"prerelease":false,"assets":[{"name":"release.json","browser_download_url":"https://x/release.json"}]}]""";
        const string manifest = """{"version":"1.0.0","channel":"stable","assets":[{"name":"capataz-1.0.0-win-x64.zip","rid":"win-x64","sha256":"aa"}]}""";
        using var http = new HttpClient(new FakeFeedHandler(json, manifest));
        var data = Directory.CreateDirectory(Path.Combine(_root, "data")).FullName;
        var request = new UpdateRequest(Path.Combine(_root, "install"), data, "http://127.0.0.1:1", "stable", null, false, false, null);

        var code = await UpdateApplier.RunAsync(request, new ReleaseFeed(http), "1.0.0", CancellationToken.None);

        Assert.Equal(UpdateApplier.Done, code);
        Assert.Contains("\"phase\":\"done\"", File.ReadAllText(Updater.StatusPath(data)));
        Assert.False(Directory.Exists(Path.Combine(_root, "install")));
    }

    [Fact]
    public async Task Rollback_without_a_previous_version_fails_before_stopping_anything()
    {
        var data = Directory.CreateDirectory(Path.Combine(_root, "data")).FullName;
        var install = Directory.CreateDirectory(Path.Combine(_root, "install")).FullName;
        var request = new UpdateRequest(install, data, "http://127.0.0.1:1", "stable", null, Rollback: true, false, null);

        var code = await UpdateApplier.RunAsync(request, new ReleaseFeed(new HttpClient()), "1.0.0", CancellationToken.None);

        Assert.Equal(UpdateApplier.Failed, code);
        var status = File.ReadAllText(Updater.StatusPath(data));
        Assert.Contains("nothing was changed", status);
        Assert.DoesNotContain("stopping", File.ReadAllText(Updater.LogPath(data)));
    }

    private sealed class FakeFeedHandler(string releases, string manifest) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.RequestUri!.AbsolutePath.EndsWith("release.json", StringComparison.Ordinal) ? manifest : releases;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
        }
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
