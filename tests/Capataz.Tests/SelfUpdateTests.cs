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
        Assert.False(Updater.TryResolve(_root, null, null, _root, out _, out var error));

        Assert.Contains("--repo", error);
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
