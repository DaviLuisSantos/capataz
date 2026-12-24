using Capataz.Client;
using Capataz.Core.Jobs;

namespace Capataz.Server;

/// <summary>
/// What <c>POST /config/apply</c> answers: "restarting" now, "waiting" for the running jobs to finish first, or
/// "launch_failed" when the replacement could not be started (this server then keeps running). An update answers
/// "updating" instead of "restarting": the updater publishes before stopping this server.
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
    private Func<bool>? _pendingAction;
    private bool _pendingIsUpdate;

    /// <param name="serverArgs">The command-line arguments this server was started with, without the leading <c>serve</c>.</param>
    public ServerRestart(
        JobRunnerHost jobs, JobAdmission admission, IHostApplicationLifetime lifetime, Func<int, IReadOnlyList<string>, bool> launchReplacement,
        IReadOnlyList<string> serverArgs)
        : this(() => admission.Active(jobs), lifetime, launchReplacement, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(200), serverArgs)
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
    public ApplyResult Request(bool whenIdle) => Request(whenIdle, Restart, "restarting");

    /// <summary>
    /// Runs <paramref name="action"/> now when no job runs (or <paramref name="whenIdle"/> is false), or as soon as
    /// none does. Unlike a restart this server is not stopped here: the action stops it when it is ready (the updater
    /// publishes first), so a failure in the action leaves this server running.
    /// </summary>
    public ApplyResult RequestUpdate(bool whenIdle, Func<bool> action) => Request(whenIdle, action, "updating");

    private ApplyResult Request(bool whenIdle, Func<bool> action, string startedStatus)
    {
        var running = _running();
        var runNow = running == 0 || !whenIdle;
        lock (_gate)
        {
            if (runNow)
            {
                // An update asked with "now" supersedes whatever was waiting for the jobs to end.
                _pendingAction = null;
            }
            else if (_scheduled)
            {
                // The newest request replaces what is waiting, except that a restart never drops an update: the
                // update restarts the server too.
                if (startedStatus == "updating" || !_pendingIsUpdate)
                {
                    _pendingAction = action;
                    _pendingIsUpdate = startedStatus == "updating";
                }
                return new ApplyResult("waiting", running);
            }
            else
            {
                _pendingAction = action;
                _pendingIsUpdate = startedStatus == "updating";
                _scheduled = true;
                _ = RunWhenIdleAsync();
                return new ApplyResult("waiting", running);
            }
        }
        return new ApplyResult(action() ? startedStatus : "launch_failed", running);
    }

    private async Task RunWhenIdleAsync()
    {
        try
        {
            while (true)
            {
                while (_running() > 0)
                    await Task.Delay(_pollInterval).ConfigureAwait(false);

                Func<bool>? action;
                lock (_gate)
                {
                    action = _pendingAction;
                    _pendingAction = null;
                    if (action is null)
                        return;
                }
                action();
            }
        }
        finally
        {
            lock (_gate)
            {
                _scheduled = false;
                if (_pendingAction is not null)
                {
                    _scheduled = true;
                    _ = RunWhenIdleAsync();
                }
            }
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
