using System.Diagnostics;

namespace Capataz.Client;

/// <summary>What <see cref="ServerBootstrap.EnsureAsync"/> found or did.</summary>
public enum ServerStartResult
{
    /// <summary>/health answered on the first try: nothing was started.</summary>
    AlreadyRunning,

    /// <summary>The server was launched and answered /health before the timeout.</summary>
    Started,

    /// <summary>The launcher could not start the process.</summary>
    LaunchFailed,

    /// <summary>The process was launched but /health did not answer in time.</summary>
    TimedOut,
}

/// <summary>
/// Brings the server up when nothing answers on /health: the logic behind <c>capataz run</c> (and the other commands
/// that need a server) and behind the desktop app.
/// </summary>
public static class ServerBootstrap
{
    /// <summary>
    /// Returns at once when <paramref name="isHealthy"/> answers; otherwise calls <paramref name="launch"/> once and
    /// polls <paramref name="isHealthy"/> every <paramref name="pollInterval"/> until <paramref name="timeout"/>.
    /// </summary>
    public static async Task<ServerStartResult> EnsureAsync(
        Func<CancellationToken, Task<bool>> isHealthy,
        Func<CancellationToken, Task<bool>> launch,
        TimeSpan timeout,
        TimeSpan pollInterval,
        CancellationToken ct)
    {
        if (await isHealthy(ct).ConfigureAwait(false))
            return ServerStartResult.AlreadyRunning;

        if (!await launch(ct).ConfigureAwait(false))
            return ServerStartResult.LaunchFailed;

        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < timeout)
        {
            if (await isHealthy(ct).ConfigureAwait(false))
                return ServerStartResult.Started;
            await Task.Delay(pollInterval, ct).ConfigureAwait(false);
        }
        return await isHealthy(ct).ConfigureAwait(false) ? ServerStartResult.Started : ServerStartResult.TimedOut;
    }

    /// <summary>
    /// The command that runs <c>serve</c> with the given capataz executable. Under <c>dotnet capataz.dll</c> the
    /// executable is the host, so the entry assembly goes first. Null when there is nothing to run.
    /// </summary>
    public static (string Exe, IReadOnlyList<string> Args)? ServeCommand(string? exe, string? entryAssembly)
    {
        if (string.IsNullOrEmpty(exe)) return null;
        var args = new List<string>();
        if (string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(entryAssembly)) return null;
            args.Add(entryAssembly);
        }
        args.Add("serve");
        return (exe, args);
    }

    /// <summary>Starts <paramref name="exe"/> detached and without a window; false when it could not be started.</summary>
    public static bool StartDetached(string exe, IReadOnlyList<string> args, string? workingDirectory = null)
    {
        try
        {
            workingDirectory ??= Path.GetDirectoryName(exe) is { Length: > 0 } dir ? dir : AppContext.BaseDirectory;
            ProcessStartInfo psi;
            if (OperatingSystem.IsWindows())
            {
                psi = new ProcessStartInfo(exe)
                {
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = workingDirectory,
                    Arguments = string.Join(' ', args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)),
                };
            }
            else
            {
                psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, WorkingDirectory = workingDirectory };
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("nohup \"$0\" \"$@\" >/dev/null 2>&1 &");
                psi.ArgumentList.Add(exe);
                foreach (var a in args) psi.ArgumentList.Add(a);
            }
            using var process = Process.Start(psi);
            return process is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
