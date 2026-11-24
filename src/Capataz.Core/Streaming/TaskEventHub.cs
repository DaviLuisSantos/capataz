using System.Text.Json;
using System.Threading.Channels;
using Capataz.Core.Events;

namespace Capataz.Core.Streaming;

/// <summary>An item on the live stream. Durable items carry their sequence number; worker output does not.</summary>
public sealed record StreamEvent(string TaskId, int? Seq, string Type, DateTimeOffset OccurredAt, JsonElement Data)
{
    public bool Durable => Seq is not null;

    public static StreamEvent FromDurable(TaskEvent e) => new(e.TaskId, e.Seq, e.Type, e.OccurredAt, e.Payload);

    public static StreamEvent Transient<T>(string taskId, string type, DateTimeOffset at, T data) =>
        new(taskId, null, type, at, JsonSerializer.SerializeToElement(data, CapatazJson.Options));
}

/// <summary>In-memory fan-out of live events per task.</summary>
public sealed class TaskEventHub
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<Channel<StreamEvent>>> _subscribers = new();

    public Subscription Subscribe(string taskId)
    {
        var channel = Channel.CreateUnbounded<StreamEvent>(new UnboundedChannelOptions { SingleWriter = false, SingleReader = true });
        lock (_gate)
        {
            if (!_subscribers.TryGetValue(taskId, out var list))
                _subscribers[taskId] = list = [];
            list.Add(channel);
        }
        return new Subscription(this, taskId, channel);
    }

    public void Publish(StreamEvent e)
    {
        Channel<StreamEvent>[] targets;
        lock (_gate)
        {
            if (!_subscribers.TryGetValue(e.TaskId, out var list))
                return;
            targets = [.. list];
        }
        foreach (var c in targets)
            c.Writer.TryWrite(e);
    }

    private void Unsubscribe(string taskId, Channel<StreamEvent> channel)
    {
        lock (_gate)
        {
            if (_subscribers.TryGetValue(taskId, out var list))
            {
                list.Remove(channel);
                if (list.Count == 0)
                    _subscribers.Remove(taskId);
            }
        }
        channel.Writer.TryComplete();
    }

    public sealed class Subscription(TaskEventHub hub, string taskId, Channel<StreamEvent> channel) : IDisposable
    {
        public ChannelReader<StreamEvent> Reader => channel.Reader;

        public void Dispose() => hub.Unsubscribe(taskId, channel);
    }
}
