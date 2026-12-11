using Capataz.Client;
using Capataz.Core.Jobs;

namespace Capataz.Server;

/// <summary>
/// What <c>POST /config/apply</c> answers: "restarting" now, "waiting" for the running jobs to finish first, or
/// "launch_failed" when the replacement could not be started (this server then keeps running).
/// </summary>
public sealed record ApplyResult(string Status, int RunningJobs);

/// <summary>
/// Applies configuration by restarting the server: a replacement <c>serve</c> is launched with <c>CAPATAZ_WAIT_PID</c> set
/// to this process and the same command-line arguments, and this one stops; the replacement waits for it to exit before
/// it opens the port. The server stops only after the replacement was started.
/// </summary>
public sealed class ServerRestart
{
    /// <summary>The variable that tells a starting server which process to wait for.</summary>
    public const string WaitPidVariable = "CAPATAZ_WAIT_PID";

    private readonly Func<int> _running;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly Func<int, IReadOnlyList<string>, bool> _launchReplacement;
    private readonly IReadOnlyList<string> _serverArgs;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _stopDelay;
    private readonly object _gate = new();
    private bool _scheduled;

    /// <param name="serverArgs">The command-line arguments this server was started with, without the leading <c>serve</c>.</param>
    public ServerRestart(
        JobRunnerHost jobs, IHostApplicationLifetime lifetime, Func<int, IReadOnlyList<string>, bool> launchReplacement,
        IReadOnlyList<string> serverArgs)
        : this(() => jobs.Running, lifetime, launchReplacement, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(200), serverArgs)
    {
    }

    /// <summary>Takes the running-jobs count as a function and the delays, so a test can drive it without real waiting.</summary>
    public ServerRestart(
        Func<int> running, IHostApplicationLifetime lifetime, Func<int, IReadOnlyList<string>, bool> launchReplacement,
        TimeSpan pollInterval, TimeSpan stopDelay, IReadOnlyList<string>? serverArgs = null)
    {
        _running = running;
        _lifetime = lifetime;
        _launchReplacement = launchReplacement;
        _pollInterval = pollInterval;
        _stopDelay = stopDelay;
        _serverArgs = serverArgs ?? [];
    }

    /// <summary>
    /// Restarts now when no job runs (or <paramref name="whenIdle"/> is false); otherwise checks every few seconds
    /// and restarts as soon as none runs.
    /// </summary>
    public ApplyResult Request(bool whenIdle)
    {
        var running = _running();
        if (running == 0 || !whenIdle)
            return new ApplyResult(Restart() ? "restarting" : "launch_failed", running);

        lock (_gate)
        {
            if (!_scheduled)
            {
                _scheduled = true;
                _ = WaitForIdleAsync();
            }
        }
        return new ApplyResult("waiting", running);
    }

    private async Task WaitForIdleAsync()
    {
        try
        {
            while (_running() > 0)
                await Task.Delay(_pollInterval).ConfigureAwait(false);
            Restart();
        }
        finally
        {
            lock (_gate)
                _scheduled = false;
        }
    }

    /// <summary>Launches the replacement and, only if it started, stops this server shortly after. False leaves this server running.</summary>
    private bool Restart()
    {
        if (!_launchReplacement(Environment.ProcessId, _serverArgs))
            return false;
        _ = Task.Run(async () =>
        {
            await Task.Delay(_stopDelay).ConfigureAwait(false);
            _lifetime.StopApplication();
        });
        return true;
    }

    /// <summary>
    /// Starts <c>&lt;this executable&gt; serve &lt;args&gt;</c> detached with <c>CAPATAZ_WAIT_PID</c> set to <paramref name="pid"/>,
    /// so the replacement keeps the port, data directory and other options this server was started with.
    /// </summary>
    public static bool LaunchReplacement(int pid, IReadOnlyList<string> serverArgs)
    {
        if (ServerBootstrap.ServeCommand(Environment.ProcessPath, System.Reflection.Assembly.GetEntryAssembly()?.Location) is not { } command)
            return false;
        // "serve" is already the last of the command's arguments; the server's own arguments follow it.
        var args = command.Args.Concat(serverArgs).ToList();

        // The detached start inherits this process's environment, so the variable is set only around it.
        var previous = Environment.GetEnvironmentVariable(WaitPidVariable);
        try
        {
            Environment.SetEnvironmentVariable(WaitPidVariable, pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return ServerBootstrap.StartDetached(command.Exe, args, AppContext.BaseDirectory);
        }
        finally
        {
            Environment.SetEnvironmentVariable(WaitPidVariable, previous);
        }
    }
}
