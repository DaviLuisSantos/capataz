using System.Diagnostics;
using System.Runtime.InteropServices;
using Capataz.Core.Processes;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>
/// Tests that change <see cref="ProcessRunner.InterruptGrace"/> (a static) or depend on its default run alone, so a
/// test elsewhere never sees another grace than the one it expects.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class InterruptGraceCollection
{
    public const string Name = "InterruptGrace";
}

[Collection(InterruptGraceCollection.Name)]
public class ProcessInterruptTests
{
    // Node handles SIGINT on Unix and Ctrl+C (CTRL_C_EVENT) on Windows under the same listener.
    private const string Script = """
        const fs = require('node:fs');
        process.on('SIGINT', () => { fs.writeFileSync(process.argv[2], 'interrupted'); process.exit(0); });
        console.log('ready');
        setInterval(() => {}, 1000);
        """;

    private static async Task<(ProcessResult Result, bool Interrupted, TimeSpan Elapsed)> RunUntilReadyThenCancelAsync(TempDir dir)
    {
        var node = ExecutableResolver.Resolve("node");
        Assert.True(node is not null, "node was not found on PATH");
        var script = Path.Combine(dir.Path, "child.cjs");
        var marker = Path.Combine(dir.Path, "interrupted.txt");
        await File.WriteAllTextAsync(script, Script);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var spec = new ProcessSpec { FileName = node!, Arguments = [script, marker], WorkingDirectory = dir.Path };
        var sw = Stopwatch.StartNew();
        var result = await ProcessRunner.RunAsync(spec, line =>
        {
            if (line.Text.Trim() == "ready")
                cts.Cancel();
            return ValueTask.CompletedTask;
        }, TimeSpan.FromMinutes(1), cts.Token);
        sw.Stop();
        return (result, File.Exists(marker), sw.Elapsed);
    }

    [Fact]
    public async Task Interrupted_child_exits_by_itself_within_the_grace()
    {
        var previous = ProcessRunner.InterruptGrace;
        ProcessRunner.InterruptGrace = TimeSpan.FromSeconds(10);
        try
        {
            using var dir = new TempDir("capataz-interrupt");
            var (result, interrupted, elapsed) = await RunUntilReadyThenCancelAsync(dir);

            Assert.True(result.Cancelled);
            Assert.False(result.TimedOut);
            Assert.True(interrupted, "the child did not get the interrupt (it was killed instead)");
            Assert.True(elapsed < TimeSpan.FromSeconds(9), $"took {elapsed}; the child waited for the kill?");
        }
        finally
        {
            ProcessRunner.InterruptGrace = previous;
        }
    }

    [Fact]
    public async Task Zero_grace_kills_right_away_as_before()
    {
        var previous = ProcessRunner.InterruptGrace;
        ProcessRunner.InterruptGrace = TimeSpan.Zero;
        try
        {
            using var dir = new TempDir("capataz-interrupt");
            var (result, interrupted, elapsed) = await RunUntilReadyThenCancelAsync(dir);

            Assert.True(result.Cancelled);
            Assert.Equal(-1, result.ExitCode);
            Assert.False(interrupted, "with no grace the child must be killed, not interrupted");
            Assert.True(elapsed < TimeSpan.FromSeconds(8), $"took {elapsed}");
        }
        finally
        {
            ProcessRunner.InterruptGrace = previous;
        }
    }

    [Fact]
    public async Task TryInterrupt_is_false_for_a_process_that_already_exited()
    {
        using var dir = new TempDir("capataz-interrupt");
        var spec = Shell.Command("exit 0", dir.Path);
        var psi = new ProcessStartInfo(spec.FileName)
        {
            WorkingDirectory = dir.Path,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (spec.RawArguments is not null)
            psi.Arguments = spec.RawArguments;
        else
            foreach (var arg in spec.Arguments)
                psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)!;
        await process.WaitForExitAsync();

        Assert.False(ProcessInterrupt.TryInterrupt(process));
    }

    /// <summary>
    /// The interrupt lets go of the console, which closes its handles: Console.Out would then write to whatever file gets
    /// the same number next. It happened to the server's database.
    /// </summary>
    [Fact]
    public void Interrupt_keeps_the_standard_output_handle_open_and_in_place()
    {
        if (!OperatingSystem.IsWindows())
            return;
        const int StdOutput = -11;
        const uint ProtectFromClose = 2;
        using var dir = new TempDir("capataz-interrupt");
        using var file = new FileStream(Path.Combine(dir.Path, "out.txt"), FileMode.Create);
        using var child = Process.Start(new ProcessStartInfo("ping", "-n 30 127.0.0.1")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
        })!;
        var handle = file.SafeFileHandle.DangerousGetHandle();
        var original = GetStdHandle(StdOutput);
        SetStdHandle(StdOutput, handle);
        try
        {
            ProcessInterrupt.TryInterrupt(child);

            Assert.Equal(handle, GetStdHandle(StdOutput));
            Assert.True(GetHandleInformation(handle, out var flags));
            Assert.Equal(ProtectFromClose, flags & ProtectFromClose);
        }
        finally
        {
            SetStdHandle(StdOutput, original);
            SetHandleInformation(handle, ProtectFromClose, 0);
            if (!child.HasExited)
                child.Kill();
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int id);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetStdHandle(int id, IntPtr handle);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetHandleInformation(IntPtr handle, out uint flags);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
}
