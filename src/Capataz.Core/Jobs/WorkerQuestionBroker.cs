using System.Collections.Concurrent;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

public enum WorkerQuestionStatus { Ok, TimedOut, NoCaller, Disabled, Empty, JobNotFound, SubtaskNotFound, JobFinished }

/// <summary>What the worker that asked gets back. <paramref name="Detail"/> says why there is no answer.</summary>
public sealed record WorkerQuestionResult(WorkerQuestionStatus Status, string? Answer = null, string? Detail = null);

/// <summary>
/// Holds the questions that running workers ask whoever created their job (from the UI, the CLI, the API or an AI
/// client), one per subtask at a time. A question is
/// recorded when it is asked and again when it ends: answered, out of time, or given up by the worker.
/// </summary>
public sealed class WorkerQuestionBroker(IEventStore store, IOptions<CapatazOptions> settings, TimeProvider time)
{
    /// <summary>Longest question and longest answer.</summary>
    public const int MaxChars = 8000;

    private sealed record Pending(string JobId, TaskCompletionSource<string> Answer);

    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Job, string Subtask), SemaphoreSlim> _turns = new();
    private readonly ConcurrentDictionary<(string Job, string Subtask), string> _waiting = new();

    /// <summary>True while a question of the subtask waits for its answer.</summary>
    public bool IsWaiting(string jobId, string subtaskId) => _waiting.ContainsKey((jobId, subtaskId));

    /// <summary>
    /// Whether someone may answer the job of these events, whatever created it. Nobody waits for a deferrable job, which
    /// runs when the machine is idle, or for a run of a paired set, which no screen follows.
    /// </summary>
    public static bool CanBeAnswered(IReadOnlyList<TaskEvent> events) =>
        !events.Any(e => e.Type == JobEventTypes.JobAccepted && e.GetPayload<JobAccepted>().Request.Deferrable == true)
        && events.FirstOrDefault(e => e.Type == JobEventTypes.JobCreated)?.GetPayload<JobCreated>() is { Paired: null };

    /// <summary>Records the question, waits for the answer and returns it.</summary>
    public async Task<WorkerQuestionResult> AskAsync(
        string jobId, string subtaskId, string? question, IReadOnlyList<string>? options, CancellationToken ct)
    {
        var asking = settings.Value.WorkerQuestions;
        if (!asking.Enabled)
            return new WorkerQuestionResult(WorkerQuestionStatus.Disabled, Detail: "Questions of workers are turned off.");
        var text = question?.Trim();
        if (string.IsNullOrEmpty(text))
            return new WorkerQuestionResult(WorkerQuestionStatus.Empty, Detail: "A question is required.");
        if (text.Length > MaxChars)
            return new WorkerQuestionResult(WorkerQuestionStatus.Empty, Detail: $"A question has at most {MaxChars} characters.");

        var key = (jobId, subtaskId);
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
            if (events.Count == 0 || events[0].Type is not (JobEventTypes.JobCreated or JobEventTypes.JobAccepted))
                return new WorkerQuestionResult(WorkerQuestionStatus.JobNotFound);
            var state = JobProjection.Fold(events, time.GetUtcNow());
            if (state.IsTerminal)
                return new WorkerQuestionResult(WorkerQuestionStatus.JobFinished, Detail: $"Job '{jobId}' has finished.");
            if (!state.Subtasks.Any(s => s.Id == subtaskId))
                return new WorkerQuestionResult(WorkerQuestionStatus.SubtaskNotFound, Detail: $"Job '{jobId}' has no subtask '{subtaskId}'.");
            if (!CanBeAnswered(events))
                return new WorkerQuestionResult(WorkerQuestionStatus.NoCaller,
                    Detail: "Nobody would answer this job. Go on with the most reasonable assumption and state it in your final message.");

            return await WaitAsync(key, text, options, TimeSpan.FromSeconds(Math.Max(1, asking.TimeoutSeconds)), ct).ConfigureAwait(false);
        }
        finally
        {
            turn.Release();
        }
    }

    /// <summary>The caller's answer. Only the first one counts; false when the question no longer waits.</summary>
    public bool Reply(string jobId, string questionId, string answer)
    {
        if (string.IsNullOrWhiteSpace(answer) || answer.Length > MaxChars
            || !_pending.TryGetValue(questionId, out var pending) || pending.JobId != jobId
            || !_pending.TryRemove(questionId, out _))
            return false;
        pending.Answer.TrySetResult(answer);
        return true;
    }

    private async Task<WorkerQuestionResult> WaitAsync(
        (string Job, string Subtask) key, string question, IReadOnlyList<string>? choices, TimeSpan limit, CancellationToken ct)
    {
        var (jobId, subtaskId) = key;
        var id = Guid.CreateVersion7().ToString("N");
        var scope = new EventScope(jobId, subtaskId);
        var pending = new Pending(jobId, new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
        _pending[id] = pending;
        _waiting[key] = id;
        try
        {
            await store.AppendAsync(jobId, JobEventTypes.WorkerQuestionAsked,
                new WorkerQuestionAsked(id, subtaskId, question, choices is { Count: > 0 } ? choices : null, time.GetUtcNow() + limit),
                scope, ct).ConfigureAwait(false);

            string? answer;
            try
            {
                try
                {
                    answer = await pending.Answer.Task.WaitAsync(limit, time, ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Whoever removes the entry decides: an answer given at this very moment wins.
                    answer = _pending.TryRemove(id, out _) ? null : await pending.Answer.Task.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // The worker gave up: the question ends too, so it does not stay open for the caller.
                await store.AppendAsync(jobId, JobEventTypes.WorkerQuestionAnswered,
                    new WorkerQuestionAnswered(id, subtaskId, null), scope, CancellationToken.None).ConfigureAwait(false);
                throw;
            }

            await store.AppendAsync(jobId, JobEventTypes.WorkerQuestionAnswered,
                new WorkerQuestionAnswered(id, subtaskId, answer, TimedOut: answer is null),
                scope, CancellationToken.None).ConfigureAwait(false);
            return answer is null
                ? new WorkerQuestionResult(WorkerQuestionStatus.TimedOut,
                    Detail: "No answer came in time. Go on with the most reasonable assumption and state it in your final message.")
                : new WorkerQuestionResult(WorkerQuestionStatus.Ok, answer);
        }
        finally
        {
            _pending.TryRemove(id, out _);
            _waiting.TryRemove(key, out _);
        }
    }
}
