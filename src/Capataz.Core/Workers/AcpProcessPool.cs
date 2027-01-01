using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>
/// Keeps ACP agent processes alive between runs. A lease owns one process exclusively: the caller runs its own
/// <c>session/new</c> on it and, on release, a healthy process goes back to the idle list of its worker name and is
/// killed after <see cref="AcpWorkerOptions.IdleSeconds"/> without use. A concurrent run of the same worker starts
/// another process instead of waiting; a failed run discards its process, so the next lease starts a fresh one.
/// </summary>
public sealed class AcpProcessPool(
    TimeProvider time) : IAsyncDisposable
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, List<AcpConnection>> _idle = new(StringComparer.Ordinal);

    /// <summary>A session a later run may prompt again, on the process that holds it and for the folder it worked in.</summary>
    private sealed record KeptSession(AcpConnection Connection, string Cwd, DateTimeOffset At);

    // A task forgets its sessions when it ends; the age only covers one that never did.
    private static readonly TimeSpan KeptSessionLifetime = TimeSpan.FromMinutes(30);
    private readonly Dictionary<(string Worker, string SessionId), KeptSession> _kept = [];
    private int _started;
    private bool _disposed;

    /// <summary>How many agent processes this pool has started so far (a reused process is not counted again).</summary>
    public int ProcessesStarted => Volatile.Read(ref _started);

    /// <summary>
    /// Takes an idle process of the worker, or starts one. The process is exclusive until the lease is disposed. A
    /// process that keeps no session is preferred, so the ones that do stay free for their next round.
    /// </summary>
    public Task<AcpLease> AcquireAsync(string name, AcpWorkerOptions o, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        AcpConnection? connection = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            DropStaleSessions();
            if (_idle.TryGetValue(name, out var list))
            {
                while (list.Count > 0 && connection is null)
                {
                    var index = list.FindLastIndex(c => !_kept.Values.Any(k => k.Connection == c));
                    if (index < 0) index = list.Count - 1;
                    var candidate = list[index];
                    list.RemoveAt(index);
                    candidate.CancelIdleTimer();
                    if (candidate.IsAlive)
                        connection = candidate;
                    else
                        candidate.Dispose();
                }
            }
        }

        if (connection is not null)
            return Task.FromResult(new AcpLease(this, name, o, connection, reused: true));

        var exe = ExecutableResolver.Resolve(o.Executable)
            ?? throw new InvalidOperationException($"ACP executable '{o.Executable}' was not found on PATH.");
        // Neutral directory: the agent gets each run's worktree through session/new, and a process parked in a
        // worktree would keep that directory locked on Windows after the job is discarded.
        var started = AcpConnection.Start(exe, o, Path.GetTempPath(), name, servesManyFolders: true);
        Interlocked.Increment(ref _started);
        return Task.FromResult(new AcpLease(this, name, o, started, reused: false));
    }

    /// <summary>
    /// Takes the idle process that keeps <paramref name="sessionId"/> for <paramref name="cwd"/>; null when it died,
    /// expired or is serving another run. The session is no longer kept: a run that may be continued keeps it again.
    /// </summary>
    internal AcpLease? TryAcquireSession(string name, AcpWorkerOptions o, string sessionId, string cwd)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            DropStaleSessions();
            if (!_kept.Remove((name, sessionId), out var kept) || kept.Cwd != cwd || !kept.Connection.IsAlive
                || !_idle.TryGetValue(name, out var list) || !list.Remove(kept.Connection))
                return null;
            var connection = kept.Connection;
            connection.CancelIdleTimer();
            return new AcpLease(this, name, o, connection, reused: true);
        }
    }

    /// <summary>Lets a later run of the worker continue <paramref name="sessionId"/>, until <see cref="ForgetSession"/>.</summary>
    internal void KeepSession(string name, string sessionId, string cwd, AcpConnection connection)
    {
        lock (_gate)
            _kept[(name, sessionId)] = new KeptSession(connection, cwd, _time.GetUtcNow());
    }

    /// <summary>No run will continue the session: its process no longer counts as reserved for it.</summary>
    internal void ForgetSession(string name, string sessionId)
    {
        lock (_gate)
            _kept.Remove((name, sessionId));
    }

    /// <summary>Callers hold the lock.</summary>
    private void DropStaleSessions()
    {
        var now = _time.GetUtcNow();
        foreach (var (key, kept) in _kept)
            if (now - kept.At >= KeptSessionLifetime || !kept.Connection.IsAlive)
                _kept.Remove(key);
    }

    internal void Release(string name, AcpWorkerOptions o, AcpConnection connection, bool healthy)
    {
        if (!healthy || !connection.IsAlive)
        {
            connection.Dispose();
            return;
        }

        connection.ClearStderrSink();
        lock (_gate)
        {
            if (!_disposed)
            {
                if (!_idle.TryGetValue(name, out var list))
                    _idle[name] = list = [];
                list.Add(connection);
                if (o.IdleSeconds > 0)
                {
                    var cts = new CancellationTokenSource();
                    connection.SetIdleTimer(cts);
                    _ = ExpireAsync(list, connection, TimeSpan.FromSeconds(o.IdleSeconds), cts);
                }
                return;
            }
        }

        connection.Dispose();
    }

    private async Task ExpireAsync(List<AcpConnection> list, AcpConnection connection, TimeSpan idle, CancellationTokenSource cts)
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
            removed = list.Remove(connection);
        if (removed)
            connection.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        List<AcpConnection> all = [];
        lock (_gate)
        {
            if (_disposed)
                return ValueTask.CompletedTask;
            _disposed = true;
            foreach (var list in _idle.Values)
            {
                all.AddRange(list);
                list.Clear();
            }
            _idle.Clear();
            _kept.Clear();
        }

        foreach (var c in all)
        {
            c.CancelIdleTimer();
            c.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}

/// <summary>Exclusive hold on a pooled ACP process. Disposing it returns the process to the pool unless it was invalidated.</summary>
public sealed class AcpLease : IAsyncDisposable
{
    private readonly AcpProcessPool _pool;
    private readonly string _name;
    private readonly AcpWorkerOptions _options;
    private int _released;
    private volatile bool _invalid;

    internal AcpLease(AcpProcessPool pool, string name, AcpWorkerOptions options, AcpConnection connection, bool reused)
    {
        _pool = pool;
        _name = name;
        _options = options;
        Connection = connection;
        Reused = reused;
    }

    internal AcpConnection Connection { get; }

    /// <summary>True when the process served an earlier run (its <c>initialize</c> handshake is already done).</summary>
    public bool Reused { get; }

    /// <summary>Marks the process as unusable (failed, timed out, cancelled): it is killed on release instead of pooled.</summary>
    public void Invalidate() => _invalid = true;

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
            _pool.Release(_name, _options, Connection, healthy: !_invalid);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Raised when the agent process closed its output (or its input) before answering a request.</summary>
internal sealed class AcpConnectionLostException(string message) : InvalidOperationException(message);

/// <summary>Raised when the agent is alive but sent nothing for <see cref="AcpWorkerOptions.SilenceTimeoutSeconds"/>.</summary>
internal sealed class AcpSilentException(string message) : InvalidOperationException(message);

/// <summary>One ACP agent process with its stdio pipes and a rolling tail of its stderr.</summary>
internal sealed class AcpConnection
{
    private readonly Process _process;
    private readonly IDisposable _tracked;
    private WindowsJob? _job;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Queue<string> _errTail = new();
    private readonly Task _stderrPump;
    private Func<OutputLine, ValueTask>? _stderrSink;
    private CancellationTokenSource? _idleTimer;
    private readonly Channel<string> _lines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleWriter = true });
    private int _nextId;

    private AcpConnection(Process process, string name)
    {
        _process = process;
        _tracked = ActiveProcessRegistry.Track(process.Id, name);
        _stderrPump = Task.Run(PumpStderrAsync, CancellationToken.None);
        _ = Task.Run(PumpStdoutAsync, CancellationToken.None);
    }

    /// <summary>Set once the <c>initialize</c> handshake succeeded; a reused process skips it.</summary>
    public bool Initialized { get; set; }

    public bool IsAlive
    {
        get
        {
            try { return !_process.HasExited; }
            catch { return false; }
        }
    }

    public int ExitCode
    {
        get
        {
            try { return _process.HasExited ? _process.ExitCode : -1; }
            catch { return -1; }
        }
    }

    /// <summary>Why the sandbox of this process is incomplete; null when there is nothing to say.</summary>
    public string? SandboxWarning { get; private set; }

    /// <param name="sandbox">Confines the process to <paramref name="workingDirectory"/>; never for a shared process.</param>
    public static AcpConnection Start(
        string exe, AcpWorkerOptions options, string workingDirectory, string? workerName = null,
        bool servesManyFolders = false, SandboxPolicy? sandbox = null)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var fileName = exe;
        IReadOnlyList<string> arguments = options.Arguments;
        if (sandbox is not null)
            (fileName, arguments) = OsSandbox.Command(sandbox, exe, arguments, workingDirectory);
        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);
        if (sandbox is not null)
            OsSandbox.RemoveSecrets(psi, sandbox);
        // Before the configured variables: an explicit value wins over the cleanup.
        WorkerEnvironment.Apply(psi,
            WorkerEnvironment.Overrides(options.KeepVariables, servesManyFolders ? null : workingDirectory));
        foreach (var (k, v) in options.Environment)
            psi.Environment[k] = v;
        if (!servesManyFolders)
            FolderEnvironment.Apply(psi);

        var process = new Process { StartInfo = psi };
        process.Start();
        string? warning = null;
        var job = sandbox is null ? null : WindowsJob.TryAssign(process, out warning);
        return new AcpConnection(process, workerName ?? Path.GetFileNameWithoutExtension(exe))
        {
            _job = job,
            SandboxWarning = warning,
        };
    }

    public int NextId() => Interlocked.Increment(ref _nextId);

    /// <summary>Starts a run on this process: drops the previous run's stderr tail and routes new stderr lines to the sink.</summary>
    public void BeginRun(Func<OutputLine, ValueTask> stderrSink)
    {
        lock (_errTail)
            _errTail.Clear();
        _stderrSink = stderrSink;
    }

    public void ClearStderrSink() => _stderrSink = null;

    public string? ErrorTail()
    {
        lock (_errTail)
            return _errTail.Count > 0 ? string.Join('\n', _errTail) : null;
    }

    /// <summary>
    /// A write was cancelled half way: the agent's input may hold a partial line, so nothing more can be said to it
    /// (no <c>session/cancel</c>, no reuse).
    /// </summary>
    public bool WriteTorn { get; private set; }

    public async Task SendAsync(object payload, CancellationToken ct)
    {
        var line = JsonSerializer.Serialize(payload, CapatazJson.Options);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _process.StandardInput.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            WriteTorn = true;
            throw;
        }
        catch (IOException ex)
        {
            throw new AcpConnectionLostException($"ACP agent closed its input: {ex.Message}");
        }
        catch (ObjectDisposedException ex)
        {
            throw new AcpConnectionLostException($"ACP agent closed its input: {ex.Message}");
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// The agent's next line; null when it closed its output. A cancelled wait loses no line, so the conversation can go
    /// on (for <c>session/cancel</c>, or the next run on a pooled process).
    /// </summary>
    public async ValueTask<string?> ReadLineAsync(CancellationToken ct)
    {
        try { return await _lines.Reader.ReadAsync(ct).ConfigureAwait(false); }
        catch (ChannelClosedException) { return null; }
    }

    public void SetIdleTimer(CancellationTokenSource timer) => _idleTimer = timer;

    public void CancelIdleTimer()
    {
        var timer = Interlocked.Exchange(ref _idleTimer, null);
        try { timer?.Cancel(); } catch (ObjectDisposedException) { /* already expired */ }
    }

    /// <summary>Closes stdin and gives the agent a moment to exit by itself before killing it.</summary>
    public async Task CloseGracefullyAsync(TimeSpan grace)
    {
        try { _process.StandardInput.Close(); } catch { /* ignore */ }
        using var cts = new CancellationTokenSource(grace);
        try { await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
        catch { Kill(); }
        await FinishAsync().ConfigureAwait(false);
    }

    public void Kill()
    {
        CancelIdleTimer();
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch { /* ignore */ }
    }

    /// <summary>Waits briefly for the stderr pump to drain after the process ended.</summary>
    public async Task FinishAsync()
    {
        // In the sandbox nothing the agent started outlives it.
        _job?.Dispose();
        try { await _stderrPump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch { /* ignore */ }
    }

    public void Dispose()
    {
        Kill();
        _job?.Dispose();
        _tracked.Dispose();
        try { _process.Dispose(); } catch { /* ignore */ }
    }

    /// <summary>
    /// Reads all the time, not only while an answer is awaited: an agent whose output nobody reads stops reading too, and a
    /// prompt larger than the pipe (one with an image) would never get through.
    /// </summary>
    private async Task PumpStdoutAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
                _lines.Writer.TryWrite(line);
        }
        catch { /* process gone */ }
        finally { _lines.Writer.TryComplete(); }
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
