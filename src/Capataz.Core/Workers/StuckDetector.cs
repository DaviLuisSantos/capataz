using System.Text.RegularExpressions;

namespace Capataz.Core.Workers;

/// <summary>
/// Detects repeated identical tool invocations or identical error/output lines within a worker run.
/// Thread-safe: worker stdout/stderr callbacks and optional idle checks may read/update simultaneously.
/// </summary>
public sealed partial class StuckDetector
{
    private readonly StuckDetectionOptions _options;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();

    private (string Tool, string? Target, string? Scope)? _lastActivity;
    private int _activityRepeats;

    private string? _lastLine;
    private int _lineRepeats;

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
        if (!_options.Enabled || _options.RepeatToolThreshold <= 0)
            return null;

        var key = (
            Tool: activity.Tool.Trim(),
            Target: Normalize(activity.Target),
            Scope: Normalize(activity.Scope));
        if (string.IsNullOrEmpty(key.Tool))
            return null;

        lock (_gate)
        {
            _lastProgressAt = _time.GetUtcNow();
            if (TriggeredReason is not null)
                return TriggeredReason;

            if (_lastActivity == key)
                _activityRepeats++;
            else
            {
                _lastActivity = key;
                _activityRepeats = 1;
            }

            if (_activityRepeats >= _options.RepeatToolThreshold)
            {
                var detail = key.Target ?? key.Scope;
                TriggeredReason = detail is null
                    ? $"repeated tool '{key.Tool}' {_activityRepeats} times"
                    : $"repeated tool '{key.Tool}' on '{detail}' {_activityRepeats} times";
                return TriggeredReason;
            }
        }
        return null;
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
                TriggeredReason = $"no worker output for {_options.MaxIdleSeconds}s";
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
