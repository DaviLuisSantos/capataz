using System.Diagnostics;
using System.Text;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>
/// Keeps the <c>claude</c> process of a conversation alive between its messages (<c>--input-format stream-json</c>):
/// the next message goes to the same process, without starting the CLI and its MCP servers again and with the
/// provider cache still warm. An idle process is kept under the session id it answered with, so the next message of
/// the thread, which resumes that session, finds it; it is killed after a while without use. A process is used by one
/// run at a time: a run takes it out and parks it again when the answer is complete. The rounds of a task use it the
/// same way, and forget the session when the task ends.
/// </summary>
public sealed class ClaudeLiveSessions(TimeProvider time) : IAsyncDisposable
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, ClaudeLiveProcess> _idle = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WarmEntry> _warm = new(StringComparer.Ordinal);
    private readonly Dictionary<string, decimal> _totals = new(StringComparer.Ordinal);
    private readonly Queue<string> _totalOrder = new();
    private int _started;
    private bool _disposed;

    /// <summary>How many processes were started so far (a reused one is not counted again).</summary>
    public int ProcessesStarted => Volatile.Read(ref _started);

    /// <summary>How many processes wait for the next message of their conversation.</summary>
    public int IdleCount
    {
        get { lock (_gate) return _idle.Count; }
    }

    /// <summary>The idle process of <paramref name="sessionId"/>, when it is alive and was started the same way; else null.</summary>
    public ClaudeLiveProcess? Take(string? sessionId, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;
        ClaudeLiveProcess? found;
        lock (_gate)
        {
            if (_disposed || !_idle.Remove(sessionId, out found))
                return null;
        }
        found.CancelIdleTimer();
        if (found.IsAlive && found.Fingerprint == fingerprint)
            return found;
        // Another configuration (MCP servers, model, folder) or a dead process: the run starts its own.
        found.Dispose();
        return null;
    }

    /// <summary>How many sessions keep their total; past it the oldest one is dropped.</summary>
    private const int TotalsLimit = 1000;

    /// <summary>
    /// Keeps the raw <c>total_cost_usd</c> the CLI reported for a session: a run that resumes it reports that much again.
    /// Kept in memory only, and not dropped by <see cref="Forget"/>: several runs may resume the same session.
    /// </summary>
    public void RecordTotal(string? sessionId, decimal? total)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || total is not { } value)
            return;
        lock (_gate)
        {
            if (!_totals.ContainsKey(sessionId))
            {
                _totalOrder.Enqueue(sessionId);
                if (_totalOrder.Count > TotalsLimit)
                    _totals.Remove(_totalOrder.Dequeue());
            }
            _totals[sessionId] = value;
        }
    }

    /// <summary>The total recorded for <paramref name="sessionId"/>; zero when there is none.</summary>
    public decimal TotalOf(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return 0;
        lock (_gate)
            return _totals.GetValueOrDefault(sessionId);
    }

    /// <summary>How long <see cref="Forget"/> waits for a killed process to let go of its folder.</summary>
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(5);

    /// <summary>Kills the idle process of a session no run will continue, and waits for it to exit.</summary>
    public void Forget(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return;
        ClaudeLiveProcess? found;
        lock (_gate)
        {
            if (!_idle.Remove(sessionId, out found))
                return;
        }
        found.Stop(ExitWait);
    }

    /// <summary>How long a warmed process (see <see cref="Warm"/>) waits for the first message before it is killed.</summary>
    public static readonly TimeSpan WarmIdle = TimeSpan.FromSeconds(120);

    /// <summary>How many processes wait, started or starting, for the first message of a new conversation.</summary>
    public int WarmCount
    {
        get { lock (_gate) return _warm.Count; }
    }

    private sealed class WarmEntry(string fingerprint)
    {
        public string Fingerprint { get; } = fingerprint;
        public ClaudeLiveProcess? Process { get; set; }
        public CancellationTokenSource? Timer { get; set; }
    }

    /// <summary>
    /// Starts, without sending any prompt, the process the first message of a new conversation of
    /// <paramref name="workspaceKey"/> would start, and keeps it for <paramref name="idle"/>. One process per workspace: a
    /// request with another fingerprint replaces the one kept, a repeated one does nothing. A failure to start is
    /// swallowed (the first message then starts its own process). True when this call started a process.
    /// </summary>
    public bool Warm(string workspaceKey, string fingerprint, Func<ClaudeLiveProcess> start, TimeSpan idle)
    {
        if (idle <= TimeSpan.Zero)
            return false;
        var entry = new WarmEntry(fingerprint);
        ClaudeLiveProcess? replaced = null;
        lock (_gate)
        {
            if (_disposed)
                return false;
            if (_warm.TryGetValue(workspaceKey, out var current))
            {
                if (current.Fingerprint == fingerprint)
                    return false;
                replaced = Detach(current);
            }
            _warm[workspaceKey] = entry;
        }
        replaced?.Dispose();

        ClaudeLiveProcess process;
        try
        {
            process = start();
        }
        catch
        {
            lock (_gate)
            {
                if (_warm.TryGetValue(workspaceKey, out var cur) && ReferenceEquals(cur, entry))
                    _warm.Remove(workspaceKey);
            }
            return false;
        }

        var cts = new CancellationTokenSource();
        var keep = false;
        lock (_gate)
        {
            // Taken, replaced or disposed while it was starting: nobody waits for this process any more.
            if (!_disposed && _warm.TryGetValue(workspaceKey, out var cur) && ReferenceEquals(cur, entry))
            {
                entry.Process = process;
                entry.Timer = cts;
                keep = true;
            }
        }
        if (!keep)
        {
            cts.Dispose();
            process.Dispose();
            return false;
        }
        _ = ExpireWarmAsync(workspaceKey, entry, idle, cts);
        return true;
    }

    /// <summary>
    /// The warmed process of <paramref name="workspaceKey"/> for the first message of a conversation, when it is alive
    /// and was started the same way. Whatever is kept for the workspace is used up by this call: another fingerprint
    /// (or a dead process) is killed and the caller starts its own.
    /// </summary>
    public ClaudeLiveProcess? TakeWarm(string? workspaceKey, string fingerprint)
    {
        WarmEntry? found;
        ClaudeLiveProcess? process;
        lock (_gate)
        {
            if (_disposed || !_warm.Remove(workspaceKey ?? "", out found))
                return null;
            process = Detach(found);
        }
        if (process is null)
            return null;
        if (process.IsAlive && found.Fingerprint == fingerprint)
            return process;
        process.Dispose();
        return null;
    }

    /// <summary>Stops the timer of an entry that left the dictionary; returns its process, null while it still starts.</summary>
    private static ClaudeLiveProcess? Detach(WarmEntry entry)
    {
        try { entry.Timer?.Cancel(); } catch (ObjectDisposedException) { /* already expired */ }
        var process = entry.Process;
        entry.Process = null;
        return process;
    }

    private async Task ExpireWarmAsync(string key, WarmEntry entry, TimeSpan idle, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(idle, _time, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            cts.Dispose();
        }

        ClaudeLiveProcess? expired = null;
        lock (_gate)
        {
            if (_warm.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
            {
                _warm.Remove(key);
                expired = entry.Process;
                entry.Process = null;
            }
        }
        expired?.Dispose();
    }

    public ClaudeLiveProcess Start(ProcessStartInfo psi, string fingerprint, string? configPath, string? approvalToken)
    {
        lock (_gate)
            ObjectDisposedException.ThrowIf(_disposed, this);
        var process = ClaudeLiveProcess.Start(psi, fingerprint, configPath, approvalToken);
        Interlocked.Increment(ref _started);
        return process;
    }

    /// <summary>Keeps the process for the next message of <paramref name="sessionId"/>; anything else kills it.</summary>
    public void Park(string? sessionId, ClaudeLiveProcess process, TimeSpan idle)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || idle <= TimeSpan.Zero || !process.IsAlive)
        {
            process.Dispose();
            return;
        }

        ClaudeLiveProcess? replaced = null;
        lock (_gate)
        {
            if (_disposed)
            {
                replaced = process;
            }
            else
            {
                _idle.Remove(sessionId, out replaced);
                _idle[sessionId] = process;
                var cts = new CancellationTokenSource();
                process.SetIdleTimer(cts);
                _ = ExpireAsync(sessionId, process, idle, cts);
            }
        }
        replaced?.Dispose();
    }

    private async Task ExpireAsync(string sessionId, ClaudeLiveProcess process, TimeSpan idle, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(idle, _time, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            cts.Dispose();
        }

        bool removed;
        lock (_gate)
            removed = _idle.TryGetValue(sessionId, out var current) && ReferenceEquals(current, process) && _idle.Remove(sessionId);
        if (removed)
            process.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        List<ClaudeLiveProcess> all;
        lock (_gate)
        {
            if (_disposed)
                return ValueTask.CompletedTask;
            _disposed = true;
            all = [.. _idle.Values];
            _idle.Clear();
            foreach (var entry in _warm.Values)
            {
                if (Detach(entry) is { } warmed)
                    all.Add(warmed);
            }
            _warm.Clear();
        }
        foreach (var p in all)
            p.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>One <c>claude</c> process that reads its messages from stdin, with a rolling tail of its stderr.</summary>
public sealed class ClaudeLiveProcess
{
    private readonly Process? _process;
    private readonly IDisposable? _tracked;
    private readonly string? _configPath;
    private readonly Queue<string> _errTail = new();
    private readonly Task _stderrPump;
    private Func<OutputLine, ValueTask>? _stderrSink;
    private CancellationTokenSource? _idleTimer;
    private Task<string?>? _pendingRead;
    private int _disposed;

    private ClaudeLiveProcess(Process process, string fingerprint, string? configPath, string? approvalToken)
    {
        _process = process;
        _configPath = configPath;
        Fingerprint = fingerprint;
        ApprovalToken = approvalToken;
        _tracked = ActiveProcessRegistry.Track(process.Id, "claude");
        _stderrPump = Task.Run(PumpStderrAsync, CancellationToken.None);
    }

    private ClaudeLiveProcess(string fingerprint)
    {
        Fingerprint = fingerprint;
        _stderrPump = Task.CompletedTask;
    }

    /// <summary>A handle with no operating-system process behind it: alive until disposed. For tests of the pool.</summary>
    public static ClaudeLiveProcess Detached(string fingerprint) => new(fingerprint);

    /// <summary>What the process was started with; a run with other arguments cannot use it.</summary>
    public string Fingerprint { get; }

    /// <summary>The approval secret written in its MCP configuration, which later runs borrow.</summary>
    public string? ApprovalToken { get; }

    /// <summary>
    /// <c>total_cost_usd</c> of the last answer: the CLI adds up the whole life of the process, and what the session it
    /// resumed had cost before, which is what this starts with.
    /// </summary>
    public decimal LastTotalCost { get; set; }

    public bool IsAlive
    {
        get
        {
            if (_process is null)
                return Volatile.Read(ref _disposed) == 0;
            try { return !_process.HasExited; }
            catch { return false; }
        }
    }

    public static ClaudeLiveProcess Start(ProcessStartInfo psi, string fingerprint, string? configPath, string? approvalToken)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardInputEncoding = utf8;
        psi.StandardOutputEncoding = utf8;
        psi.StandardErrorEncoding = utf8;
        var process = new Process { StartInfo = psi };
        process.Start();
        return new ClaudeLiveProcess(process, fingerprint, configPath, approvalToken);
    }

    /// <summary>Starts a run: drops the previous run's stderr tail and routes new stderr lines to the sink.</summary>
    public void BeginRun(Func<OutputLine, ValueTask> stderrSink)
    {
        lock (_errTail)
            _errTail.Clear();
        _stderrSink = stderrSink;
    }

    public void EndRun() => _stderrSink = null;

    public string ErrorTail()
    {
        lock (_errTail)
            return string.Join('\n', _errTail);
    }

    /// <summary>Writes one line to stdin. False when the process no longer reads.</summary>
    public async Task<bool> WriteLineAsync(string line, CancellationToken ct)
    {
        try
        {
            await _process!.StandardInput.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>
    /// The next stdout line, or null at the end of the output. A cancelled wait leaves the read pending, so no line is
    /// cut in half; the caller kills the process anyway.
    /// </summary>
    public async ValueTask<string?> ReadLineAsync(CancellationToken ct)
    {
        var read = _pendingRead ??= _process!.StandardOutput.ReadLineAsync(CancellationToken.None).AsTask();
        var line = await read.WaitAsync(ct).ConfigureAwait(false);
        _pendingRead = null;
        return line;
    }

    public void SetIdleTimer(CancellationTokenSource timer) => _idleTimer = timer;

    public void CancelIdleTimer()
    {
        var timer = Interlocked.Exchange(ref _idleTimer, null);
        try { timer?.Cancel(); } catch (ObjectDisposedException) { /* already expired */ }
    }

    /// <summary>As <see cref="Dispose"/>, returning only after the process exited (or <paramref name="wait"/> passed).</summary>
    public void Stop(TimeSpan wait)
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(wait);
            }
        }
        catch { /* already gone */ }
        Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        CancelIdleTimer();
        _stderrSink = null;
        try
        {
            if (_process is { HasExited: false })
                _process.Kill(entireProcessTree: true);
        }
        catch { /* ignore */ }
        _tracked?.Dispose();
        try { _process?.Dispose(); } catch { /* ignore */ }
        if (_configPath is not null)
        {
            try { File.Delete(_configPath); } catch (IOException) { /* best effort */ } catch (UnauthorizedAccessException) { /* best effort */ }
        }
    }

    private async Task PumpStderrAsync()
    {
        try
        {
            while (await _process!.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                lock (_errTail)
                {
                    _errTail.Enqueue(line);
                    while (_errTail.Count > 20) _errTail.Dequeue();
                }
                if (_stderrSink is { } sink)
                    await sink(new OutputLine(OutputStream.StdErr, line)).ConfigureAwait(false);
            }
        }
        catch { /* process gone */ }
    }
}
