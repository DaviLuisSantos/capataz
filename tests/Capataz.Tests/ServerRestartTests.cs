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
            () => 0, lifetime, pid => { launched.Add(pid); return true; }, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10));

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
            () => Volatile.Read(ref running), lifetime, pid => { lock (launched) launched.Add(pid); return true; },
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
            () => 1, new FakeLifetime(), _ => { launched++; return true; }, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10));

        var result = restart.Request(whenIdle: false);

        Assert.Equal("restarting", result.Status);
        Assert.Equal(1, result.RunningJobs);
        Assert.Equal(1, launched);
    }
}
