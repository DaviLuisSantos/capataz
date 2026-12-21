using System.Collections.Concurrent;
using Capataz.Core.Processes;
using Capataz.Core.Workers;

namespace Capataz.Tests.Support;

/// <summary>
/// A worker that keeps sessions: it records the prompt and settings of each run and returns a new session id each time.
/// With <see cref="RejectResume"/>, a run that asks to resume fails as if the session did not exist.
/// </summary>
public sealed class SessionRecordingWorker : IWorker, ISessionWorker, IChatModelDefault
{
    private int _calls;

    public string Name => "fake-session";

    public bool ResumesSessions => true;

    public string? DefaultChatModel { get; set; }

    public bool RejectResume { get; set; }

    public ConcurrentQueue<(string Prompt, WorkerSettings? Settings, string? SessionId)> Calls { get; } = new();

    public void Reset()
    {
        RejectResume = false;
        DefaultChatModel = null;
        Calls.Clear();
    }

    public Task<WorkerResult> RunAsync(
        string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
        CancellationToken cancellationToken, WorkerSettings? settings = null)
    {
        if (RejectResume && settings?.ResumeSession is not null)
        {
            Calls.Enqueue((prompt, settings, null));
            return Task.FromResult(new WorkerResult(1, null, null, false, false, TimeSpan.Zero, SessionUnusable: true));
        }

        var session = $"session-{Interlocked.Increment(ref _calls)}";
        Calls.Enqueue((prompt, settings, session));
        return Task.FromResult(new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), "Hello.", false, false, TimeSpan.Zero,
            SessionId: session));
    }
}
