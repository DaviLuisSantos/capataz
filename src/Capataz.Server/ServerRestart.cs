using Capataz.Client;
using Capataz.Core.Jobs;

namespace Capataz.Server;

/// <summary>What <c>POST /config/apply</c> answers: "restarting" now, or "waiting" for the running jobs to finish first.</summary>
public sealed record ApplyResult(string Status, int RunningJobs);

/// <summary>
/// Applies configuration by restarting the server: a replacement <c>serve</c> is launched with <c>CAPATAZ_WAIT_PID</c> set
/// to this process and this one stops; the replacement waits for it to exit before it opens the port.
/// </summary>
public sealed class ServerRestart
{
    /// <summary>The variable that tells a starting server which process to wait for.</summary>
    public const string WaitPidVariable = "CAPATAZ_WAIT_PID";

    private readonly Func<int> _running;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly Func<int, bool> _launchReplacement;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _stopDelay;
    private readonly object _gate = new();
    private bool _scheduled;

    public ServerRestart(JobRunnerHost jobs, IHostApplicationLifetime lifetime, Func<int, bool> launchReplacement)
        : this(() => jobs.Running, lifetime, launchReplacement, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(200))
    {
    }

    /// <summary>Takes the running-jobs count as a function and the delays, so a test can drive it without real waiting.</summary>
    public ServerRestart(
        Func<int> running, IHostApplicationLifetime lifetime, Func<int, bool> launchReplacement, TimeSpan pollInterval,
        TimeSpan stopDelay)
    {
        _running = running;
        _lifetime = lifetime;
        _launchReplacement = launchReplacement;
        _pollInterval = pollInterval;
        _stopDelay = stopDelay;
    }

    /// <summary>
    /// Restarts now when no job runs (or <paramref name="whenIdle"/> is false); otherwise checks every few seconds
    /// and restarts as soon as none runs.
    /// </summary>
    public ApplyResult Request(bool whenIdle)
    {
        var running = _running();
        if (running == 0 || !whenIdle)
        {
            Restart();
            return new ApplyResult("restarting", running);
        }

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

    private void Restart()
    {
        if (!_launchReplacement(Environment.ProcessId))
            return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(_stopDelay).ConfigureAwait(false);
            _lifetime.StopApplication();
        });
    }

    /// <summary>Starts <c>&lt;this executable&gt; serve</c> detached with <c>CAPATAZ_WAIT_PID</c> set to <paramref name="pid"/>.</summary>
    public static bool LaunchReplacement(int pid)
    {
        if (ServerBootstrap.ServeCommand(Environment.ProcessPath, System.Reflection.Assembly.GetEntryAssembly()?.Location) is not { } command)
            return false;

        // The detached start inherits this process's environment, so the variable is set only around it.
        var previous = Environment.GetEnvironmentVariable(WaitPidVariable);
        Environment.SetEnvironmentVariable(WaitPidVariable, pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        try
        {
            return ServerBootstrap.StartDetached(command.Exe, command.Args, AppContext.BaseDirectory);
        }
        finally
        {
            Environment.SetEnvironmentVariable(WaitPidVariable, previous);
        }
    }
}
