using System.Text.Json;
using System.Threading.Channels;
using Capataz.Core.Events;

namespace Capataz.Core.Streaming;

/// <summary>
/// An item on the live stream. Durable items carry their sequence number and global id; worker output does not.
/// </summary>
public sealed record StreamEvent(
    string TaskId,
    int? Seq,
    string Type,
    DateTimeOffset OccurredAt,
    JsonElement Data,
    string? JobId = null,
    string? SubtaskId = null,
    long? Id = null)
{
    public bool Durable => Seq is not null;

    public static StreamEvent FromDurable(TaskEvent e) =>
        new(e.TaskId, e.Seq, e.Type, e.OccurredAt, e.Payload, e.JobId, e.SubtaskId, e.Id);

    public static StreamEvent Transient<T>(string taskId, string type, DateTimeOffset at, T data, string? jobId = null, string? subtaskId = null) =>
        new(taskId, null, type, at, JsonSerializer.SerializeToElement(data, CapatazJson.Options), jobId, subtaskId);
}

/// <summary>In-memory fan-out of live events per task and per job.</summary>
public sealed class TaskEventHub
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<Channel<StreamEvent>>> _taskSubscribers = new();
    private readonly Dictionary<string, List<Channel<StreamEvent>>> _jobSubscribers = new();
    private readonly List<Channel<StreamEvent>> _globalSubscribers = [];

    public Subscription Subscribe(string taskId) => Add(_taskSubscribers, taskId);

    public Subscription SubscribeJob(string jobId) => Add(_jobSubscribers, jobId);

    public Subscription SubscribeAll()
    {
        var channel = Channel.CreateUnbounded<StreamEvent>(new UnboundedChannelOptions { SingleWriter = false, SingleReader = true });
        lock (_gate)
            _globalSubscribers.Add(channel);
        return new Subscription(this, null, "", channel);
    }

    private Subscription Add(Dictionary<string, List<Channel<StreamEvent>>> map, string key)
    {
        var channel = Channel.CreateUnbounded<StreamEvent>(new UnboundedChannelOptions { SingleWriter = false, SingleReader = true });
        lock (_gate)
        {
            if (!map.TryGetValue(key, out var list))
                map[key] = list = [];
            list.Add(channel);
        }
        return new Subscription(this, map, key, channel);
    }

    public void Publish(StreamEvent e)
    {
        Channel<StreamEvent>[] targets;
        lock (_gate)
        {
            List<Channel<StreamEvent>> all = [];
            if (_taskSubscribers.TryGetValue(e.TaskId, out var taskList))
                all.AddRange(taskList);
            if (e.JobId is not null && _jobSubscribers.TryGetValue(e.JobId, out var jobList))
                all.AddRange(jobList);
            if (_globalSubscribers.Count > 0)
                all.AddRange(_globalSubscribers);
            targets = [.. all];
        }
        foreach (var c in targets)
            c.Writer.TryWrite(e);
    }

    private void Unsubscribe(Dictionary<string, List<Channel<StreamEvent>>>? map, string key, Channel<StreamEvent> channel)
    {
        lock (_gate)
        {
            if (map is null)
            {
                _globalSubscribers.Remove(channel);
            }
            else if (map.TryGetValue(key, out var list))
            {
                list.Remove(channel);
                if (list.Count == 0)
                    map.Remove(key);
            }
        }
        channel.Writer.TryComplete();
    }

    public sealed class Subscription(
        TaskEventHub hub,
        Dictionary<string, List<Channel<StreamEvent>>>? map,
        string key,
        Channel<StreamEvent> channel) : IDisposable
    {
        public ChannelReader<StreamEvent> Reader => channel.Reader;

        public void Dispose() => hub.Unsubscribe(map, key, channel);
    }
}
