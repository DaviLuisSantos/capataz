using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Workers;

namespace Capataz.Server;

/// <summary>The body of <c>GET /jobs/{id}/activity</c>.</summary>
/// <param name="Truncated">Older calls were left out (only the most recent are returned).</param>
/// <param name="Approximate">The calls were rebuilt from the raw worker logs: times are those of the start of the worker, without durations.</param>
public sealed record JobActivityResponse(bool Truncated, bool Approximate, long LastSeq, IReadOnlyList<ToolCall> Items);

/// <summary>
/// Reads the tool calls of a job: from its activity file when it has one; otherwise rebuilt, streaming, from the raw
/// worker logs of its tasks (jobs run before the activity file existed).
/// </summary>
public static class JobActivityReader
{
    public const int MaxItems = 1000;

    /// <summary>Null when the job does not exist. The existence check comes before any file path is built.</summary>
    public static async Task<JobActivityResponse?> ReadAsync(
        string jobId, IEventStore store, ToolCallRecorder recorder, DataPaths paths, CancellationToken ct, int max = MaxItems)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct);
        if (events.Count == 0 || events[0].Type is not (JobEventTypes.JobCreated or JobEventTypes.JobAccepted))
            return null;

        var page = recorder.Read(jobId, max);
        if (page.Exists)
            return new JobActivityResponse(page.Truncated, false, page.LastSeq, page.Items);

        return await RebuildAsync(events, paths, max, ct);
    }

    private static async Task<JobActivityResponse> RebuildAsync(
        IReadOnlyList<TaskEvent> events, DataPaths paths, int max, CancellationToken ct)
    {
        var order = new LinkedList<string>();
        var calls = new Dictionary<string, ToolCall>(StringComparer.Ordinal);
        long seq = 0;
        var truncated = false;

        foreach (var started in events.Where(e => e.Type == EventTypes.WorkerStarted).OrderBy(e => e.Id))
        {
            ct.ThrowIfCancellationRequested();
            var taskId = started.TaskId;
            if (string.IsNullOrEmpty(taskId) || taskId.IndexOfAny(['/', '\\']) >= 0 || taskId.Contains(".."))
                continue;
            string? worker = null;
            try { worker = started.GetPayload<WorkerStarted>().Worker; } catch (Exception) { /* a payload we cannot read */ }

            var path = paths.WorkerLog(taskId);
            if (!File.Exists(path))
                continue;

            var parser = new ToolCallParser();
            var mine = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync(ct) is { } line)
                {
                    IReadOnlyList<ToolCallSignal> signals;
                    try { signals = parser.Feed(line); }
                    catch (Exception) { continue; }

                    foreach (var s in signals)
                    {
                        var id = $"{taskId}:0:{s.CallId}";
                        if (!s.Ended)
                        {
                            if (calls.ContainsKey(id))
                                continue;
                            calls[id] = new ToolCall(id, ++seq, taskId, started.SubtaskId, ToolCallSource.Worker, worker, s.Kind,
                                s.Tool, s.Target, s.Scope, s.Description, ToolCallState.Unknown, started.OccurredAt);
                            order.AddLast(id);
                            mine.Add(id);
                            if (calls.Count > max)
                            {
                                calls.Remove(order.First!.Value);
                                order.RemoveFirst();
                                truncated = true;
                            }
                            continue;
                        }

                        var state = s.Succeeded switch { true => ToolCallState.Ok, false => ToolCallState.Error, null => ToolCallState.Unknown };
                        if (calls.TryGetValue(id, out var existing))
                            calls[id] = existing with { State = state, ExitCode = s.ExitCode, Error = s.Error };
                        else if (!mine.Contains(id))
                        {
                            // An end whose start was not seen (or was already dropped by the cap).
                            calls[id] = new ToolCall(id, ++seq, taskId, started.SubtaskId, ToolCallSource.Worker, worker, s.Kind,
                                s.Tool, s.Target, s.Scope, s.Description, state, started.OccurredAt, null, null, s.ExitCode, s.Error);
                            order.AddLast(id);
                            mine.Add(id);
                            if (calls.Count > max)
                            {
                                calls.Remove(order.First!.Value);
                                order.RemoveFirst();
                                truncated = true;
                            }
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A log that cannot be read leaves its task out.
            }
        }

        var items = order.Select(id => calls[id]).ToList();
        return new JobActivityResponse(truncated, true, items.Count == 0 ? 0 : items[^1].Seq, items);
    }
}
