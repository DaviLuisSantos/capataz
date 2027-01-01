using System.Security.Cryptography;
using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;

namespace Capataz.Core.Jobs;

/// <summary>The session left by an answer run, to be resumed by the next message of the thread.</summary>
public sealed record AnswerSession(string SessionId, string Dir, string? Key, string Worker);

/// <summary>Finds the session of the previous answer and decides whether it can be resumed.</summary>
public static class AnswerSessions
{
    /// <summary>Última execução "answer" concluída com sucesso do job anterior, com SessionId e não compactada; senão null.</summary>
    public static AnswerSession? Find(IReadOnlyList<TaskEvent> previousJobEvents)
    {
        var completed = previousJobEvents
            .Where(e => e.Type == EventTypes.TaskCompleted)
            .Select(e => e.TaskId)
            .ToHashSet(StringComparer.Ordinal);
        var workers = new Dictionary<string, string>(StringComparer.Ordinal); // by task
        AnswerSession? found = null;
        foreach (var e in previousJobEvents)
        {
            if (e.Type == EventTypes.WorkerStarted)
            {
                workers[e.TaskId] = e.GetPayload<WorkerStarted>().Worker;
            }
            else if (e.Type == EventTypes.WorkerFinished && e.SubtaskId == DirectAnswerer.SubtaskId
                && completed.Contains(e.TaskId) && workers.TryGetValue(e.TaskId, out var worker))
            {
                var run = e.GetPayload<WorkerFinished>();
                if (!run.SessionCompacted && !string.IsNullOrWhiteSpace(run.SessionId) && !string.IsNullOrWhiteSpace(run.SessionDir))
                    found = new AnswerSession(run.SessionId, run.SessionDir, run.SessionKey, worker);
            }
        }

        return found;
    }

    /// <summary>Hash estável de: modo (chat/pergunta), nomes dos MCP em ordem, commit base (vazio no chat sem repositório) e texto do contexto do projeto.</summary>
    public static string Key(bool chat, IReadOnlyList<string>? mcpServers, string? baseCommit, string? projectContext)
    {
        var names = (mcpServers ?? [])
            .Select(n => n.Trim())
            .Order(StringComparer.OrdinalIgnoreCase)
            .ThenBy(n => n, StringComparer.Ordinal)
            .ToArray();
        // Serialized as JSON so that no value can run into the next one.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            new object[] { chat ? "chat" : "question", names, baseCommit ?? "", projectContext ?? "" });
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    /// <summary>Retoma só com mesmo worker (sem diferenciar maiúsculas), mesma pasta (RealPath) e mesma chave.</summary>
    public static bool CanResume(AnswerSession? previous, string worker, string dir, string key) =>
        previous is not null
        && string.Equals(previous.Worker, worker, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Normalize(previous.Dir), Normalize(dir),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
        && string.Equals(previous.Key, key, StringComparison.Ordinal);

    /// <summary>
    /// Whether a later turn was written into <paramref name="session"/>, the one <paramref name="jobId"/> answered in. The
    /// process kept between two messages answers the next one in the same session, so the id of a turn stops being a
    /// picture of the conversation up to it: another version of that next turn would read the answer it replaces.
    /// </summary>
    /// <param name="asking">The job that wants to resume the session; it does not count.</param>
    public static async Task<bool> MovedOnAsync(
        IEventStore store, string jobId, AnswerSession session, string asking, CancellationToken ct)
    {
        var next = await store.FindByPayloadAsync(
            JobEventTypes.JobCreated, $"\"continuesFrom\":\"{jobId}\"", DateTimeOffset.MinValue, 100, ct).ConfigureAwait(false);
        foreach (var turn in next)
        {
            if (turn.TaskId == asking || turn.GetPayload<JobCreated>().ContinuesFrom != jobId)
                continue;
            var events = await store.ReadJobAsync(turn.TaskId, 0, ct).ConfigureAwait(false);
            foreach (var started in events.Where(e => e.Type == EventTypes.WorkerStarted && e.SubtaskId == DirectAnswerer.SubtaskId))
            {
                if (!string.Equals(started.GetPayload<WorkerStarted>().Worker, session.Worker, StringComparison.OrdinalIgnoreCase))
                    continue;
                // A run with no end, or that did not say where it answered, may have left its message in the session.
                var run = events.LastOrDefault(e => e.Type == EventTypes.WorkerFinished && e.TaskId == started.TaskId)?.GetPayload<WorkerFinished>();
                if (run is null || run.ResumedFrom == session.SessionId && (run.SessionId is null || run.SessionId == session.SessionId))
                    return true;
            }
        }
        return false;
    }

    private static string Normalize(string dir) => Path.TrimEndingDirectorySeparator(RealPath.Resolve(dir));
}
