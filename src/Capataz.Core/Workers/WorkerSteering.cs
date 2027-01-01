using System.Threading.Channels;

namespace Capataz.Core.Workers;

/// <summary>How a correction reached a running worker (recorded in <c>subtask.steered</c>).</summary>
public static class SteerMethods
{
    /// <summary>
    /// The turn is interrupted and the correction goes in the same conversation: Codex app-server (<c>turn/interrupt</c>,
    /// then <c>turn/start</c>) and a live claude process (an <c>interrupt</c> control request, then a user message).
    /// </summary>
    public const string TurnInterrupt = "turn_interrupt";

    /// <summary>ACP: <c>session/cancel</c>, then a new <c>session/prompt</c> with the correction in the same session.</summary>
    public const string SessionCancel = "session_cancel";

    /// <summary>Any other worker: the process is stopped and the subtask runs again in the same worktree.</summary>
    public const string Restart = "restart";
}

/// <summary>
/// The corrections a person sends to one running worker (<c>/corrigir</c>). A worker that can take a correction inside
/// its running session (Codex app-server, ACP, a live claude process) calls <see cref="Accept"/> once its prompt is in flight, then reads
/// <see cref="Corrections"/>; before it returns it calls <see cref="TryFinish"/> so no correction is left unread. When
/// no worker accepted, a correction restarts the run: the running worker is cancelled and the task orchestrator runs it
/// again in the same worktree with the original prompt plus every correction so far.
/// </summary>
public sealed class WorkerSteering
{
    private readonly object _gate = new();
    private readonly Channel<string> _channel = Channel.CreateUnbounded<string>();
    private readonly List<string> _all = [];
    private string? _method;
    private bool _closed;
    private bool _restart;
    private CancellationTokenSource? _run;

    /// <summary>Corrections for a worker that accepted them in-session.</summary>
    public ChannelReader<string> Corrections => _channel.Reader;

    /// <summary>Every correction sent so far, in order.</summary>
    public IReadOnlyList<string> All
    {
        get { lock (_gate) return [.. _all]; }
    }

    /// <summary>How the running worker takes corrections in-session; null when a correction would restart it.</summary>
    public string? AcceptedMethod
    {
        get { lock (_gate) return _method; }
    }

    /// <summary>The worker takes corrections in its running session, by <paramref name="method"/> (<see cref="SteerMethods"/>).</summary>
    public void Accept(string method)
    {
        lock (_gate)
            _method ??= method;
    }

    /// <summary>
    /// The worker accepted corrections but cannot apply them in its session: it returns and the run starts again, with
    /// every correction in the prompt.
    /// </summary>
    public void Restart()
    {
        lock (_gate)
        {
            _method = null;
            _restart = true;
        }
    }

    /// <summary>
    /// The worker is about to return: true when no correction waits (later ones restart the run); false when one
    /// arrived meanwhile and the worker must handle it first.
    /// </summary>
    public bool TryFinish()
    {
        lock (_gate)
        {
            if (_channel.Reader.Count > 0)
                return false;
            _method = null;
            return true;
        }
    }

    /// <summary>
    /// Sends a correction. Returns the method that will apply it, or null when the worker is no longer running
    /// (the orchestrator closed the steering).
    /// </summary>
    public string? Post(string text)
    {
        lock (_gate)
        {
            if (_closed)
                return null;
            _all.Add(text);
            if (_method is { } method)
            {
                _channel.Writer.TryWrite(text);
                return method;
            }
            _restart = true;
            try { _run?.Cancel(); } catch (ObjectDisposedException) { }
            return SteerMethods.Restart;
        }
    }

    /// <summary>
    /// The same for a worker that takes it in its running session: the method, or null when it would have to start again, and
    /// then nothing is sent.
    /// </summary>
    public string? PostLive(string text)
    {
        lock (_gate)
            return _closed || _method is null ? null : Post(text);
    }

    /// <summary>
    /// Sends an automatic notice to a worker that takes it in its running session: the method, or null when it would have to
    /// start again, and then nothing is sent. It is not a correction of the user: no later prompt repeats it.
    /// </summary>
    public string? Nudge(string text)
    {
        lock (_gate)
        {
            if (_closed || _method is not { } method)
                return null;
            _channel.Writer.TryWrite(NudgePrefix + text);
            return method;
        }
    }

    private const string NudgePrefix = "Automatic notice from Capataz: ";

    /// <summary>
    /// Orchestrator: a run of the worker starts; a later restart cancels <paramref name="run"/>. Returns every
    /// correction so far, which the run's prompt must carry (<see cref="WithCorrections"/>).
    /// </summary>
    public IReadOnlyList<string> BeginRun(CancellationTokenSource run)
    {
        lock (_gate)
        {
            _run = run;
            _restart = false;
            _method = null;
            // Corrections a previous run accepted but never read are part of this run's prompt.
            while (_channel.Reader.TryRead(out _)) { }
            return [.. _all];
        }
    }

    /// <summary>
    /// Orchestrator: the run returned. True when a restart was asked (run again with <see cref="All"/>); otherwise the
    /// steering is closed and later corrections are refused.
    /// </summary>
    public bool EndRun()
    {
        lock (_gate)
        {
            _run = null;
            _method = null;
            if (_restart && !_closed)
                return true;
            _closed = true;
            return false;
        }
    }

    /// <summary>Refuses any later correction.</summary>
    public void Close()
    {
        lock (_gate)
        {
            _closed = true;
            _run = null;
        }
    }

    /// <summary>The text a worker that steers in-session sends as its next turn.</summary>
    public static string CorrectionTurn(string text, bool readOnly) => text.StartsWith(NudgePrefix, StringComparison.Ordinal)
        ? text + "\nKeep the work already done.\n\n" + (readOnly ? WorkerPrompts.ReadOnly : WorkerPrompts.EditOnly)
        : "Correction from the user (stop what you were doing and take it into account; keep the work already done "
        + "that is still right):\n" + text.Trim() + "\n\n" + (readOnly ? WorkerPrompts.ReadOnly : WorkerPrompts.EditOnly);

    /// <summary>The prompt of a restarted run: the original prompt plus a "Correction from the user:" section.</summary>
    public static string WithCorrections(string prompt, IReadOnlyList<string> corrections)
    {
        if (corrections.Count == 0)
            return prompt;
        var section = string.Join("\n", corrections.Select(c => "- " + c.Trim()));
        var note = "The working tree already holds the changes of the interrupted run; keep what is still right.";
        var readOnly = WorkerPrompts.IsReadOnly(prompt);
        return prompt.TrimEnd() + "\n\nCorrection from the user:\n" + section + "\n" + (readOnly ? "" : note + "\n")
            + (readOnly ? WorkerPrompts.ReadOnly : WorkerPrompts.EditOnly);
    }
}
