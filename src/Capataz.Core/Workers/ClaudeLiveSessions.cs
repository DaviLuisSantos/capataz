using System.Diagnostics;
using System.Text;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>
/// Keeps the <c>claude</c> process of a conversation alive between its messages (<c>--input-format stream-json</c>):
/// the next message goes to the same process, without starting the CLI and its MCP servers again and with the
/// provider cache still warm. An idle process is kept under the session id it answered with, so the next message of
/// the thread, which resumes that session, finds it; it is killed after a while without use. A process is used by one
/// run at a time: a run takes it out and parks it again when the answer is complete.
/// </summary>
public sealed class ClaudeLiveSessions(TimeProvider time) : IAsyncDisposable
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, ClaudeLiveProcess> _idle = new(StringComparer.Ordinal);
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
        }
        foreach (var p in all)
            p.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>One <c>claude</c> process that reads its messages from stdin, with a rolling tail of its stderr.</summary>
public sealed class ClaudeLiveProcess
{
    private readonly Process _process;
    private readonly IDisposable _tracked;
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

    /// <summary>What the process was started with; a run with other arguments cannot use it.</summary>
    public string Fingerprint { get; }

    /// <summary>The approval secret written in its MCP configuration, which later runs borrow.</summary>
    public string? ApprovalToken { get; }

    /// <summary><c>total_cost_usd</c> of the last answer: the CLI adds up the whole life of the process.</summary>
    public decimal LastTotalCost { get; set; }

    public bool IsAlive
    {
        get
        {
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
            await _process.StandardInput.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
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
        var read = _pendingRead ??= _process.StandardOutput.ReadLineAsync(CancellationToken.None).AsTask();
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        CancelIdleTimer();
        _stderrSink = null;
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch { /* ignore */ }
        _tracked.Dispose();
        try { _process.Dispose(); } catch { /* ignore */ }
        if (_configPath is not null)
        {
            try { File.Delete(_configPath); } catch (IOException) { /* best effort */ } catch (UnauthorizedAccessException) { /* best effort */ }
        }
    }

    private async Task PumpStderrAsync()
    {
        try
        {
            while (await _process.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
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
