using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>
/// Detects repeated identical tool invocations, cycles of two to four invocations, or identical error/output lines
/// within a worker run.
/// Thread-safe: worker stdout/stderr callbacks and optional idle checks may read/update simultaneously.
/// </summary>
public sealed partial class StuckDetector
{
    /// <summary>How the reason of a run stopped for giving no output starts.</summary>
    public const string SilentPrefix = "no worker output";

    /// <summary>Seconds without output after which a running worker is shown as silent.</summary>
    public const int SilentNoticeSeconds = 90;

    /// <summary>The reason of a run stopped after <paramref name="seconds"/> without output.</summary>
    public static string SilentReason(int seconds) => $"{SilentPrefix} for {seconds}s";

    /// <summary>Whether <paramref name="reason"/> is a <see cref="SilentReason"/>, not a loop.</summary>
    public static bool IsSilence([NotNullWhen(true)] string? reason) =>
        reason?.StartsWith(SilentPrefix, StringComparison.Ordinal) == true;

    private readonly StuckDetectionOptions _options;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();

    private (string Tool, string? Target, string? Scope, string? Input)? _lastActivity;
    private int _activityRepeats;
    private readonly Queue<(string Tool, string? Target, string? Scope, string? Input)> _recentActivities = new();

    private string? _lastLine;
    private int _lineRepeats;

    // The next call is the one that made the model leave: it does not count against the new one.
    private bool _switching;

    private DateTimeOffset _lastProgressAt;

    public StuckDetector(StuckDetectionOptions? options = null, TimeProvider? time = null)
    {
        _options = options ?? new StuckDetectionOptions();
        _time = time ?? TimeProvider.System;
        _lastProgressAt = _time.GetUtcNow();
    }

    public string? TriggeredReason { get; private set; }

    /// <summary>Records one structured tool activity; returns a non-null trigger reason when stuck threshold is hit.</summary>
    public string? FeedActivity(WorkerActivity activity)
    {
        if (!_options.Enabled || (_options.RepeatToolThreshold <= 0 && _options.PingPongWindow <= 0))
            return null;

        var key = (
            Tool: activity.Tool.Trim(),
            Target: Normalize(activity.Target),
            Scope: Normalize(activity.Scope),
            // Different text for the same file (several edits that build it up) is progress, not a loop.
            activity.Input);
        if (string.IsNullOrEmpty(key.Tool))
            return null;

        lock (_gate)
        {
            _lastProgressAt = _time.GetUtcNow();
            if (TriggeredReason is not null)
                return TriggeredReason;
            if (_switching)
            {
                _switching = false;
                return null;
            }

            if (activity.Changed == true)
            {
                _lastActivity = null;
                _recentActivities.Clear();
                return null;
            }
            if (_lastActivity == key)
                _activityRepeats++;
            else
            {
                _lastActivity = key;
                _activityRepeats = 1;
            }

            if (_options.RepeatToolThreshold > 0 && _activityRepeats >= _options.RepeatToolThreshold)
            {
                var detail = key.Target ?? key.Scope;
                TriggeredReason = detail is null
                    ? $"repeated tool '{key.Tool}' {_activityRepeats} times"
                    : $"repeated tool '{key.Tool}' on '{detail}' {_activityRepeats} times";
                return TriggeredReason;
            }

            TriggeredReason = DetectPingPong(key);
            return TriggeredReason;
        }
    }

    /// <summary>Checks the configured alternating window and three complete cycles of length three or four.</summary>
    private string? DetectPingPong((string Tool, string? Target, string? Scope, string? Input) key)
    {
        var size = _options.PingPongWindow;
        if (size <= 0)
            return null;

        _recentActivities.Enqueue(key);
        if (_recentActivities.Count > Math.Max(size, 12))
            _recentActivities.Dequeue();
        var window = _recentActivities.ToArray();
        if (size >= 2 && window.Length >= size)
        {
            var start = window.Length - size;
            if (window[start] != window[start + 1]
                && window.AsSpan(start + 2).SequenceEqual(window.AsSpan(start, size - 2)))
                return $"ping-pong: {Describe(window[start])} <-> {Describe(window[start + 1])}";
        }
        for (var period = 3; period <= 4; period++)
        {
            var start = window.Length - 3 * period;
            if (start >= 0 && window.AsSpan(start, period).ToArray().Distinct().Count() >= 3
                && window.AsSpan(start + period).SequenceEqual(window.AsSpan(start, 2 * period)))
                return $"repeated cycle of {period} tool calls without progress";
        }
        return null;
    }

    private static string Describe((string Tool, string? Target, string? Scope, string? Input) key)
    {
        var detail = key.Target ?? key.Scope;
        return detail is null ? key.Tool : $"{key.Tool} '{detail}'";
    }

    /// <summary>Records one raw line; non-trivial repeated lines trigger when threshold is met.</summary>
    public string? FeedLine(string? line)
    {
        if (!_options.Enabled || _options.RepeatOutputThreshold <= 0 || string.IsNullOrWhiteSpace(line))
            return null;

        var trimmed = line.Trim();
        if (trimmed.Length < 8 || trimmed.StartsWith("{\"type\":\"status\"", StringComparison.Ordinal))
            return null;

        var normalized = MultiSpace().Replace(trimmed, " ");
        lock (_gate)
        {
            _lastProgressAt = _time.GetUtcNow();
            if (TriggeredReason is not null)
                return TriggeredReason;

            if (string.Equals(_lastLine, normalized, StringComparison.Ordinal))
                _lineRepeats++;
            else
            {
                _lastLine = normalized;
                _lineRepeats = 1;
            }

            if (_lineRepeats >= _options.RepeatOutputThreshold)
            {
                var preview = normalized.Length > 100 ? normalized[..100] + "..." : normalized;
                TriggeredReason = $"repeated output/error ({_lineRepeats}x): {preview}";
                return TriggeredReason;
            }
        }
        return null;
    }

    /// <summary>
    /// Restarts the idle count: any line of output is a sign of life, and so is a run that waits for an answer or for a tool.
    /// </summary>
    public void Touch()
    {
        lock (_gate)
            _lastProgressAt = _time.GetUtcNow();
    }

    /// <summary>
    /// Any line of the worker is a sign of life. A <see cref="LoopSwitch"/> line also restarts the repeat counts: the calls
    /// until then were of a model that is already out of the run.
    /// </summary>
    public void Observe(OutputLine line)
    {
        lock (_gate)
        {
            _lastProgressAt = _time.GetUtcNow();
            if (TriggeredReason is not null || !LoopSwitch.Is(line))
                return;
            _switching = true;
            _lastActivity = null;
            _activityRepeats = 0;
            _recentActivities.Clear();
            _lastLine = null;
            _lineRepeats = 0;
        }
    }

    /// <summary>The last sign of life, once it is <see cref="SilentNoticeSeconds"/> old; null before.</summary>
    public DateTimeOffset? SilentSince
    {
        get
        {
            lock (_gate)
                return (_time.GetUtcNow() - _lastProgressAt).TotalSeconds >= SilentNoticeSeconds ? _lastProgressAt : null;
        }
    }

    /// <summary>Checks whether idle timeout elapsed without progress. Returns trigger reason if tripped.</summary>
    public string? CheckIdle(DateTimeOffset? now = null)
    {
        if (!_options.Enabled || _options.MaxIdleSeconds <= 0)
            return null;

        var current = now ?? _time.GetUtcNow();
        lock (_gate)
        {
            if (TriggeredReason is not null)
                return TriggeredReason;
            if ((current - _lastProgressAt).TotalSeconds >= _options.MaxIdleSeconds)
            {
                TriggeredReason = SilentReason(_options.MaxIdleSeconds);
                return TriggeredReason;
            }
        }
        return null;
    }

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpace();
}

/// <summary>
/// Looks every second at how long a running worker has given no output: tells once when it goes silent and once when it is
/// back, and cancels the run at the idle limit of the detector. Dispose it when the run is over and before the source.
/// </summary>
public sealed class SilenceWatch : IAsyncDisposable
{
    private readonly StuckDetector _detector;
    private readonly Func<bool> _busy;
    private readonly Func<DateTimeOffset?, Task> _tell;
    private readonly CancellationTokenSource _run;
    private readonly PeriodicTimer _ticks;
    private readonly Task _watching;
    private DateTimeOffset? _told;

    /// <param name="busy">True while silence is expected: a tool runs, or the worker waits for an answer.</param>
    /// <param name="tell">Gets the last sign of life of a worker that went silent, null when it is back. Must not throw.</param>
    /// <param name="run">Cancelled at the idle limit.</param>
    public SilenceWatch(
        StuckDetector detector, TimeProvider time, Func<bool> busy, Func<DateTimeOffset?, Task> tell, CancellationTokenSource run)
    {
        _detector = detector;
        _busy = busy;
        _tell = tell;
        _run = run;
        _ticks = new PeriodicTimer(TimeSpan.FromSeconds(1), time);
        _watching = WatchAsync();
    }

    private async Task WatchAsync()
    {
        while (await _ticks.WaitForNextTickAsync().ConfigureAwait(false))
        {
            if (_busy())
                _detector.Touch();
            await TellAsync(_detector.SilentSince).ConfigureAwait(false);
            if (_detector.CheckIdle() is null)
                continue;
            await _run.CancelAsync().ConfigureAwait(false);
            return;
        }
    }

    private async Task TellAsync(DateTimeOffset? since)
    {
        if (since == _told)
            return;
        // Back and silent again between two looks.
        if (since is not null && _told is not null)
            await _tell(null).ConfigureAwait(false);
        _told = since;
        await _tell(since).ConfigureAwait(false);
    }

    /// <summary>A run that ended by itself is no longer silent; one that was stopped never came back.</summary>
    public async ValueTask DisposeAsync()
    {
        _ticks.Dispose();
        await _watching.ConfigureAwait(false);
        if (!_run.IsCancellationRequested)
            await TellAsync(null).ConfigureAwait(false);
    }
}
