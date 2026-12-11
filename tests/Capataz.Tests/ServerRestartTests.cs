using Capataz.Server;
using Microsoft.Extensions.Hosting;

namespace Capataz.Tests;

public sealed class ServerRestartTests
{
    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
    }

    private static async Task<bool> UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(10);
        return condition();
    }

    [Fact]
    public async Task Restarts_now_when_idle()
    {
        var lifetime = new FakeLifetime();
        var launched = new List<int>();
        var restart = new ServerRestart(
            () => 0, lifetime, (pid, _) => { launched.Add(pid); return true; }, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10));

        var result = restart.Request(whenIdle: true);

        Assert.Equal("restarting", result.Status);
        Assert.Equal(0, result.RunningJobs);
        Assert.Equal([Environment.ProcessId], launched);
        Assert.True(await UntilAsync(() => lifetime.ApplicationStopping.IsCancellationRequested));
    }

    [Fact]
    public async Task Waits_while_jobs_run()
    {
        var lifetime = new FakeLifetime();
        var running = 2;
        var launched = new List<int>();
        var restart = new ServerRestart(
            () => Volatile.Read(ref running), lifetime, (pid, _) => { lock (launched) launched.Add(pid); return true; },
            TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10));

        var result = restart.Request(whenIdle: true);

        Assert.Equal("waiting", result.Status);
        Assert.Equal(2, result.RunningJobs);
        await Task.Delay(60);
        lock (launched)
            Assert.Empty(launched);
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);

        Volatile.Write(ref running, 0);

        Assert.True(await UntilAsync(() => { lock (launched) return launched.Count == 1; }));
        Assert.Equal(Environment.ProcessId, launched[0]);
        Assert.True(await UntilAsync(() => lifetime.ApplicationStopping.IsCancellationRequested));
    }

    [Fact]
    public void Restarts_now_with_jobs_when_not_waiting()
    {
        var launched = 0;
        var restart = new ServerRestart(
            () => 1, new FakeLifetime(), (_, _) => { launched++; return true; }, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10));

        var result = restart.Request(whenIdle: false);

        Assert.Equal("restarting", result.Status);
        Assert.Equal(1, result.RunningJobs);
        Assert.Equal(1, launched);
    }

    [Fact]
    public async Task Failed_launch_reports_launch_failed_and_keeps_the_server_running()
    {
        var lifetime = new FakeLifetime();
        var launches = 0;
        var restart = new ServerRestart(
            () => 0, lifetime, (_, _) => { launches++; return false; }, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10));

        var result = restart.Request(whenIdle: true);

        Assert.Equal("launch_failed", result.Status);
        Assert.Equal(1, launches);
        await Task.Delay(100);
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);
    }

    [Fact]
    public async Task Failed_launch_after_waiting_does_not_stop_the_server()
    {
        var lifetime = new FakeLifetime();
        var running = 1;
        var launches = 0;
        var restart = new ServerRestart(
            () => Volatile.Read(ref running), lifetime, (_, _) => { Interlocked.Increment(ref launches); return false; },
            TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10));

        Assert.Equal("waiting", restart.Request(whenIdle: true).Status);
        Volatile.Write(ref running, 0);

        Assert.True(await UntilAsync(() => Volatile.Read(ref launches) == 1));
        await Task.Delay(100);
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);
    }

    [Fact]
    public void Passes_the_server_arguments_to_the_launch()
    {
        string[] serverArgs = ["--Capataz:Port=5599", "--Capataz:DataDirectory=D:\\dados capataz"];
        IReadOnlyList<string>? received = null;
        var restart = new ServerRestart(
            () => 0, new FakeLifetime(), (_, args) => { received = args; return true; }, TimeSpan.FromMilliseconds(10),
            TimeSpan.FromMilliseconds(10), serverArgs);

        var result = restart.Request(whenIdle: true);

        Assert.Equal("restarting", result.Status);
        Assert.Equal<IEnumerable<string>>(serverArgs, received!);
    }
}
