using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Streaming;

/// <summary>The tool calls of one job as read back from its activity log.</summary>
/// <param name="Exists">False when the job has no activity log.</param>
/// <param name="Truncated">True when older calls were left out to respect the <c>max</c> of the read.</param>
/// <param name="LastSeq">The highest <see cref="ToolCall.Seq"/> in the file.</param>
/// <param name="Items">One entry per call (its latest record), in order of start.</param>
public sealed record ToolCallPage(bool Exists, bool Truncated, long LastSeq, IReadOnlyList<ToolCall> Items);

/// <summary>
/// Records the tool calls of the runs of a job: one line per change of state in <c>logs/&lt;jobId&gt;.activity.jsonl</c>
/// (the full picture of the call, with an increasing <c>seq</c>) and one transient <c>tool.call</c> event on the hub.
/// Singleton, thread-safe. A failure to write or to parse never reaches the worker.
/// </summary>
public sealed class ToolCallRecorder(
    DataPaths paths,
    TimeProvider time,
    ILogger<ToolCallRecorder> logger,
    TaskEventHub hub)
{
    private sealed class JobFile
    {
        public readonly Lock Gate = new();
        public bool Loaded;
        public long Seq;
        public bool NeedsNewline;
    }

    private readonly ConcurrentDictionary<string, JobFile> _jobs = new(StringComparer.Ordinal);
    // Runs that are alive in this process, by run number: a call left "running" by any other run is "unknown".
    private readonly ConcurrentDictionary<long, byte> _activeRuns = new();
    // Starts at the process start time: a job resumed after a restart reuses its task ids, and a counter back at 1
    // would repeat the ids of the earlier runs and hide their calls.
    private long _runCounter = time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>Starts recording a run. Without a <paramref name="jobId"/> the key of the log is the <paramref name="taskId"/>.</summary>
    public ToolCallRun Begin(string? jobId, string taskId, string? subtaskId, ToolCallSource source, string? worker)
    {
        var n = Interlocked.Increment(ref _runCounter);
        _activeRuns[n] = 0;
        return new ToolCallRun(this, n, jobId ?? taskId, jobId, taskId, subtaskId, source, worker);
    }

    /// <summary>Reads the calls of a job: the record of highest <c>seq</c> per id, the <paramref name="max"/> most recent by start.</summary>
    public ToolCallPage Read(string jobId, int max = 1000)
    {
        var path = paths.ActivityLog(jobId);
        if (!File.Exists(path))
            return new ToolCallPage(false, false, 0, []);

        var latest = new Dictionary<string, ToolCall>(StringComparer.Ordinal);
        var firstSeq = new Dictionary<string, long>(StringComparer.Ordinal);
        long lastSeq = 0;
        try
        {
            foreach (var call in ReadRecords(path))
            {
                lastSeq = Math.Max(lastSeq, call.Seq);
                firstSeq.TryAdd(call.Id, call.Seq);
                if (!latest.TryGetValue(call.Id, out var current) || call.Seq >= current.Seq)
                    latest[call.Id] = call;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "Could not read the activity log of {JobId}", jobId);
            return new ToolCallPage(false, false, 0, []);
        }

        var ordered = latest.Values
            .OrderBy(c => firstSeq[c.Id])
            .Select(c => c.State == ToolCallState.Running && !IsRunActive(c) ? c with { State = ToolCallState.Unknown } : c)
            .ToList();
        var truncated = max > 0 && ordered.Count > max;
        if (truncated)
            ordered = ordered.GetRange(ordered.Count - max, max);
        return new ToolCallPage(true, truncated, lastSeq, ordered);
    }

    private bool IsRunActive(ToolCall call)
    {
        // The id is "<taskId>:<n>:<callId>".
        var prefix = call.TaskId + ":";
        if (!call.Id.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        var rest = call.Id.AsSpan(prefix.Length);
        var colon = rest.IndexOf(':');
        return colon > 0 && long.TryParse(rest[..colon], out var n) && _activeRuns.ContainsKey(n);
    }

    /// <summary>Every readable record of the file, tolerating an incomplete last line, corrupted lines and a concurrent writer.</summary>
    private static IEnumerable<ToolCall> ReadRecords(string path)
    {
        string text;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
            text = reader.ReadToEnd();

        foreach (var line in text.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            ToolCall? call = null;
            try
            {
                call = JsonSerializer.Deserialize<ToolCall>(line, CapatazJson.Options);
            }
            catch (JsonException)
            {
                // A corrupted line, or the last one still being written.
            }
            if (call is { Id: not null, TaskId: not null, Tool: not null })
                yield return call;
        }
    }

    private JobFile Job(string key)
    {
        var job = _jobs.GetOrAdd(key, _ => new JobFile());
        return job;
    }

    /// <summary>Under the job's gate: assigns the seq, appends the line, then publishes.</summary>
    internal void Record(string key, string? jobId, ToolCall call)
    {
        try
        {
            var job = Job(key);
            lock (job.Gate)
            {
                var path = paths.ActivityLog(key);
                if (!job.Loaded)
                {
                    LoadState(job, path);
                    job.Loaded = true;
                }
                var withSeq = call with { Seq = ++job.Seq };
                Append(job, path, withSeq);
                hub?.Publish(StreamEvent.Transient(withSeq.TaskId, EventTypes.ToolCall, time.GetUtcNow(), withSeq, jobId, withSeq.SubtaskId));
            }
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not record a tool call of {Key}", key);
        }
    }

    private void LoadState(JobFile job, string path)
    {
        try
        {
            if (!File.Exists(path))
                return;
            foreach (var call in ReadRecords(path))
                job.Seq = Math.Max(job.Seq, call.Seq);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 0)
            {
                stream.Seek(-1, SeekOrigin.End);
                job.NeedsNewline = stream.ReadByte() != '\n';
            }
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not read the state of the activity log {Path}", path);
        }
    }

    private void Append(JobFile job, string path, ToolCall call)
    {
        try
        {
            var json = JsonSerializer.Serialize(call, CapatazJson.Options);
            var bytes = Encoding.UTF8.GetBytes((job.NeedsNewline ? "\n" : "") + json + "\n");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            stream.Write(bytes);
            job.NeedsNewline = false;
        }
        catch (Exception e)
        {
            // The live event still goes out; the seq is spent.
            logger.LogWarning(e, "Could not write the activity log {Path}", path);
        }
    }

    internal void EndRun(long n) => _activeRuns.TryRemove(n, out _);

    internal DateTimeOffset Now => time.GetUtcNow();
}

/// <summary>
/// One run being recorded. <see cref="Feed"/> takes the stdout lines of the worker; <see cref="Dispose"/> closes the calls
/// still running as <c>unknown</c>. Not thread-safe across callers, but safe against a concurrent <see cref="Dispose"/> or
/// <see cref="IsToolRunning"/>.
/// </summary>
public sealed class ToolCallRun : IDisposable
{
    private readonly ToolCallRecorder _recorder;
    private readonly long _n;
    private readonly string _key;
    private readonly string? _jobId;
    private readonly string _taskId;
    private readonly string? _subtaskId;
    private readonly ToolCallSource _source;
    private readonly string? _worker;
    private readonly ToolCallParser _parser = new();
    private readonly Dictionary<string, ToolCall> _calls = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private bool _disposed;

    internal ToolCallRun(ToolCallRecorder recorder, long n, string key, string? jobId, string taskId,
        string? subtaskId, ToolCallSource source, string? worker)
    {
        _recorder = recorder;
        _n = n;
        _key = key;
        _jobId = jobId;
        _taskId = taskId;
        _subtaskId = subtaskId;
        _source = source;
        _worker = worker;
    }

    public void Feed(string line)
    {
        try
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                foreach (var signal in _parser.Feed(line))
                    Apply(signal);
            }
        }
        catch (Exception)
        {
            // Recording is a side channel: the worker goes on.
        }
    }

    /// <summary>True while a tool call that started has not ended: the worker is silent because the tool runs.</summary>
    public bool IsToolRunning
    {
        get
        {
            lock (_gate)
                return _calls.Values.Any(c => c.State == ToolCallState.Running);
        }
    }

    private void Apply(ToolCallSignal s)
    {
        var id = $"{_taskId}:{_n}:{s.CallId}";
        var now = _recorder.Now;
        _calls.TryGetValue(id, out var existing);

        if (!s.Ended)
        {
            if (existing is not null)
                return; // a start seen again (reconnection)
            var call = new ToolCall(id, 0, _taskId, _subtaskId, _source, _worker, s.Kind, s.Tool, s.Target, s.Scope,
                s.Description, ToolCallState.Running, now);
            _calls[id] = call;
            _recorder.Record(_key, _jobId, call);
            return;
        }

        if (existing is { State: not ToolCallState.Running })
            return; // an end seen again

        var state = s.Succeeded switch
        {
            true => ToolCallState.Ok,
            false => ToolCallState.Error,
            null => ToolCallState.Unknown,
        };
        ToolCall ended;
        if (existing is not null)
        {
            ended = existing with
            {
                State = state,
                EndedAt = now,
                DurationMs = Math.Max(0, (long)(now - existing.At).TotalMilliseconds),
                ExitCode = s.ExitCode,
                Error = s.Error,
            };
        }
        else
        {
            // An end whose start was never seen arrives as a complete signal.
            ended = new ToolCall(id, 0, _taskId, _subtaskId, _source, _worker, s.Kind, s.Tool, s.Target, s.Scope,
                s.Description, state, now, now, null, s.ExitCode, s.Error);
        }
        _calls[id] = ended;
        _recorder.Record(_key, _jobId, ended);
    }

    /// <summary>Closes the calls still running as <c>unknown</c> and releases the run.</summary>
    public void Dispose()
    {
        try
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                var now = _recorder.Now;
                foreach (var call in _calls.Values.Where(c => c.State == ToolCallState.Running).ToList())
                {
                    var unknown = call with
                    {
                        State = ToolCallState.Unknown,
                        EndedAt = now,
                        DurationMs = Math.Max(0, (long)(now - call.At).TotalMilliseconds),
                    };
                    _calls[call.Id] = unknown;
                    _recorder.Record(_key, _jobId, unknown);
                }
            }
        }
        catch (Exception)
        {
            // Never throws into the worker.
        }
        finally
        {
            _recorder.EndRun(_n);
        }
    }
}
