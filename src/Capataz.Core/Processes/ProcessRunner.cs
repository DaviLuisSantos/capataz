using System.Diagnostics;
using System.Text;

namespace Capataz.Core.Processes;

public enum OutputStream
{
    StdOut,
    StdErr,
}

public readonly record struct OutputLine(OutputStream Stream, string Text);

public sealed class ProcessSpec
{
    public required string FileName { get; init; }
    public IReadOnlyList<string> Arguments { get; init; } = [];
    /// <summary>Raw command line; used instead of <see cref="Arguments"/> when set (needed for cmd.exe quoting).</summary>
    public string? RawArguments { get; init; }
    public required string WorkingDirectory { get; init; }
    public string? StandardInput { get; init; }
    public IReadOnlyDictionary<string, string?> Environment { get; init; } = new Dictionary<string, string?>();
    /// <summary>Restriction of the process, confined to <see cref="WorkingDirectory"/> (see <see cref="OsSandbox"/>); null changes nothing.</summary>
    public SandboxPolicy? Sandbox { get; init; }
}

public sealed record ProcessResult(int ExitCode, bool TimedOut, bool Cancelled, TimeSpan Duration);

/// <summary>
/// Runs a child process, streams its output line by line and, on timeout or cancellation,
/// interrupts it and kills the whole process tree if it does not exit within <see cref="InterruptGrace"/>.
/// </summary>
public static class ProcessRunner
{
    /// <summary>How long to wait for the output pipes to close after the process exits.</summary>
    public static TimeSpan DrainTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a child process gets to exit after an interrupt before it is killed; zero = kill right away.</summary>
    public static TimeSpan InterruptGrace { get; set; } = TimeSpan.FromSeconds(5);

    public static async Task<ProcessResult> RunAsync(
        ProcessSpec spec,
        Func<OutputLine, ValueTask>? onOutput,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var fileName = spec.FileName;
        var arguments = spec.Arguments;
        if (spec.Sandbox is { } wrap)
        {
            (fileName, arguments) = OsSandbox.Command(wrap, spec.FileName, spec.Arguments, spec.WorkingDirectory);
            // A raw command line cannot be handed to the wrapper argument by argument.
            if (spec.RawArguments is not null && fileName != spec.FileName)
                throw new InvalidOperationException("A raw command line cannot run in the sandbox.");
        }
        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = spec.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = spec.StandardInput is not null,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
        };
        if (spec.StandardInput is not null)
            psi.StandardInputEncoding = utf8;
        if (spec.RawArguments is not null)
            psi.Arguments = spec.RawArguments;
        else
            foreach (var arg in arguments)
                psi.ArgumentList.Add(arg);
        if (spec.Sandbox is { } policy)
            OsSandbox.RemoveSecrets(psi, policy);
        foreach (var (key, value) in spec.Environment)
        {
            if (value is null)
                psi.Environment.Remove(key);
            else
                psi.Environment[key] = value;
        }
        FolderEnvironment.Apply(psi);

        cancellationToken.ThrowIfCancellationRequested();

        using var process = new Process { StartInfo = psi };
        var stopwatch = Stopwatch.StartNew();
        process.Start();
        string? sandboxWarning = null;
        using var job = spec.Sandbox is null ? null : WindowsJob.TryAssign(process, out sandboxWarning);
        using var tracked = ActiveProcessRegistry.Track(process.Id, Path.GetFileNameWithoutExtension(spec.FileName));

        var gate = new SemaphoreSlim(1, 1);
        if (sandboxWarning is not null && onOutput is not null)
            await onOutput(new OutputLine(OutputStream.StdErr, sandboxWarning)).ConfigureAwait(false);
        var stdout = PumpAsync(process.StandardOutput, OutputStream.StdOut, onOutput, gate);
        var stderr = PumpAsync(process.StandardError, OutputStream.StdErr, onOutput, gate);
        if (spec.StandardInput is not null)
            _ = WriteInputAsync(process, spec.StandardInput);

        using var timeoutCts = timeout is { } t ? new CancellationTokenSource(t) : new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var killed = false;
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            killed = true;
            await StopAsync(process).ConfigureAwait(false);
        }

        // In the sandbox nothing the process started outlives it.
        job?.Dispose();

        // A surviving grandchild could keep the pipes open forever; never wait unbounded.
        await Task.WhenAny(Task.WhenAll(stdout, stderr), Task.Delay(DrainTimeout)).ConfigureAwait(false);
        stopwatch.Stop();

        var cancelled = killed && cancellationToken.IsCancellationRequested;
        var timedOut = killed && !cancelled;
        return new ProcessResult(killed ? -1 : process.ExitCode, timedOut, cancelled, stopwatch.Elapsed);
    }

    /// <summary>
    /// Interrupts the process (Ctrl+C / SIGINT) and gives its whole tree <see cref="InterruptGrace"/> to exit by itself;
    /// kills what is left of the tree after that, or right away when the grace is zero or the interrupt could not be
    /// sent. The descendants are listed before the interrupt: a shell may exit and leave behind a command that ignored
    /// it, which can no longer be found from the shell and would keep the output pipes open.
    /// </summary>
    private static async Task StopAsync(Process process)
    {
        var grace = InterruptGrace;
        var descendants = grace > TimeSpan.Zero ? OpenDescendants(process) : [];
        try
        {
            if (grace > TimeSpan.Zero && ProcessInterrupt.TryInterrupt(process))
            {
                using var graceCts = new CancellationTokenSource(grace);
                try
                {
                    await process.WaitForExitAsync(graceCts.Token).ConfigureAwait(false);
                    foreach (var descendant in descendants)
                        await descendant.WaitForExitAsync(graceCts.Token).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException)
                {
                    // Did not stop in time.
                }
            }

            KillTree(process);
            foreach (var descendant in descendants)
                KillTree(descendant);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            foreach (var descendant in descendants)
                descendant.Dispose();
        }
    }

    /// <summary>The processes below <paramref name="root"/>, opened so that their ids cannot be reused meanwhile.</summary>
    internal static List<Process> OpenDescendants(Process root)
    {
        var result = new List<Process>();
        try
        {
            var rootStart = root.StartTime;
            foreach (var pid in ProcessInterrupt.Descendants(root.Id))
            {
                Process? child = null;
                try
                {
                    child = Process.GetProcessById(pid);
                    _ = child.SafeHandle;
                    // Older than the root: it only names a dead parent whose id the root now has.
                    if (child.StartTime >= rootStart)
                    {
                        result.Add(child);
                        child = null;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Already gone, or not ours to open.
                }
                finally
                {
                    child?.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // The root already exited.
        }
        return result;
    }

    public static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Access denied while exiting; nothing else to do.
        }
    }

    private static async Task WriteInputAsync(Process process, string input)
    {
        try
        {
            await process.StandardInput.WriteAsync(input).ConfigureAwait(false);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The process exited before reading its input.
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static async Task PumpAsync(StreamReader reader, OutputStream stream, Func<OutputLine, ValueTask>? onOutput, SemaphoreSlim gate)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (onOutput is null)
                    continue;
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    await onOutput(new OutputLine(stream, line)).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (IOException)
        {
        }
    }
}

public static class Shell
{
    /// <summary>Builds a spec that runs <paramref name="command"/> through the platform shell.</summary>
    public static ProcessSpec Command(string command, string workingDirectory, IReadOnlyDictionary<string, string?>? environment = null)
    {
        if (OperatingSystem.IsWindows())
        {
            // /s strips the outer quotes and runs the rest verbatim.
            return new ProcessSpec
            {
                FileName = System.Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                RawArguments = $"/d /s /c \"{command}\"",
                WorkingDirectory = workingDirectory,
                Environment = environment ?? new Dictionary<string, string?>(),
            };
        }

        return new ProcessSpec
        {
            FileName = "/bin/sh",
            Arguments = ["-c", command],
            WorkingDirectory = workingDirectory,
            Environment = environment ?? new Dictionary<string, string?>(),
        };
    }
}

public static class ExecutableResolver
{
    /// <summary>Finds an executable on PATH, honouring PATHEXT on Windows (so "codex" finds codex.cmd).</summary>
    public static string? Resolve(string name) => Shared.Resolve(name);

    private static readonly ExecutableLookup Shared = new(TimeProvider.System, Scan);

    private static string? Scan(string name)
    {
        var extensions = OperatingSystem.IsWindows()
            ? (System.Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [];
        var hasExtension = Path.HasExtension(name);

        foreach (var dir in (System.Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim('"'), name);
            if (OperatingSystem.IsWindows())
            {
                if (hasExtension && File.Exists(candidate))
                    return candidate;
                foreach (var ext in extensions)
                    if (File.Exists(candidate + ext))
                        return candidate + ext;
            }
            else if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}

/// <summary>
/// Keeps for 60 s what a search of PATH found for each executable name, a miss included (PATH does not change between
/// two jobs in a row). A rooted name is never cached: it is a single file check.
/// </summary>
public sealed class ExecutableLookup(TimeProvider time, Func<string, string?> scan)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Name, string Path), (DateTimeOffset At, string? Found)> _cache = new();

    public string? Resolve(string name)
    {
        if (Path.IsPathRooted(name))
            return File.Exists(name) ? name : null;

        var key = (name, System.Environment.GetEnvironmentVariable("PATH") ?? "");
        var now = time.GetUtcNow();
        if (_cache.TryGetValue(key, out var hit) && now - hit.At < Lifetime)
            return hit.Found;

        var found = scan(name);
        _cache[key] = (now, found);
        return found;
    }
}
