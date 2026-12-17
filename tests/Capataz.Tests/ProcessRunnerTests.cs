using System.Diagnostics;
using Capataz.Core.Processes;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class ProcessRunnerTests
{
    // The shell spawns a child that inherits stdout. If the tree were not killed,
    // the child would hold the pipe open and the run would take DrainTimeout or longer.
    private static string LongCommand => OperatingSystem.IsWindows() ? "ping -n 60 127.0.0.1" : "sleep 60; echo done";

    [Fact]
    public async Task Captures_output_and_exit_code()
    {
        using var dir = new TempDir();
        var lines = new List<string>();
        var r = await ProcessRunner.RunAsync(Shell.Command("echo hello&& exit 3", dir.Path),
            l => { lines.Add(l.Text.Trim()); return ValueTask.CompletedTask; }, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal(3, r.ExitCode);
        Assert.False(r.TimedOut);
        Assert.Contains("hello", lines);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Timeout_kills_the_whole_tree()
    {
        using var dir = new TempDir();
        var sw = Stopwatch.StartNew();
        var r = await ProcessRunner.RunAsync(Shell.Command(LongCommand, dir.Path), null, TimeSpan.FromSeconds(1), CancellationToken.None);
        sw.Stop();
        Assert.True(r.TimedOut);
        Assert.False(r.Cancelled);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"took {sw.Elapsed}; child process survived?");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Cancellation_kills_the_whole_tree()
    {
        using var dir = new TempDir();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var sw = Stopwatch.StartNew();
        var r = await ProcessRunner.RunAsync(Shell.Command(LongCommand, dir.Path), null, TimeSpan.FromMinutes(5), cts.Token);
        sw.Stop();
        Assert.True(r.Cancelled);
        Assert.False(r.TimedOut);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"took {sw.Elapsed}; child process survived?");
    }
}
