using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Persistence;

namespace Capataz.Tests.Support;

internal sealed class TeamEventStore : IEventStore
{
    private readonly List<TaskEvent> _events = [];
    private readonly object _sync = new();
    public Task<TaskEvent> AppendAsync<T>(string taskId, string type, T payload, CancellationToken ct = default) =>
        AppendAsync(taskId, type, payload, new EventScope(taskId, null), ct);
    public Task<TaskEvent> AppendAsync<T>(string streamId, string type, T payload, EventScope scope, CancellationToken ct = default)
    {
        lock (_sync)
        {
            var item = new TaskEvent(_events.Count + 1, streamId, _events.Count(e => e.TaskId == streamId) + 1, type,
                DateTimeOffset.UnixEpoch, JsonSerializer.SerializeToElement(payload, CapatazJson.Options), scope.JobId, scope.SubtaskId);
            _events.Add(item);
            return Task.FromResult(item);
        }
    }
    private Task<IReadOnlyList<TaskEvent>> Read(Func<TaskEvent, bool> predicate)
    { lock (_sync) return Task.FromResult<IReadOnlyList<TaskEvent>>(_events.Where(predicate).ToArray()); }
    public Task<IReadOnlyList<TaskEvent>> ReadAsync(string taskId, int afterSeq = 0, CancellationToken ct = default) => Read(e => e.TaskId == taskId && e.Seq > afterSeq);
    public Task<IReadOnlyList<TaskEvent>> ReadJobAsync(string jobId, long afterId = 0, CancellationToken ct = default) => Read(e => (e.JobId == jobId || e.TaskId == jobId) && e.Id > afterId);
    public Task<IReadOnlyList<TaskEvent>> ReadByTypesAsync(IReadOnlyCollection<string> types, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) =>
        Read(e => types.Contains(e.Type) && e.OccurredAt >= from && e.OccurredAt < to);
    public Task<IReadOnlyList<string>> ListJobIdsAsync(CancellationToken ct = default)
    { lock (_sync) return Task.FromResult<IReadOnlyList<string>>(_events.Where(e => e.Type == JobEventTypes.JobCreated).Select(e => e.TaskId).Distinct().ToArray()); }
    public Task<IReadOnlyList<string>> ListTaskIdsAsync(CancellationToken ct = default)
    { lock (_sync) return Task.FromResult<IReadOnlyList<string>>(_events.Where(e => e.Type == EventTypes.TaskCreated).Select(e => e.TaskId).Distinct().ToArray()); }
}
