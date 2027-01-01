using System.Text;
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

    /// <summary>
    /// The answer being written, by job. Its pieces are not stored, so whoever connects in the middle (another device, a page
    /// whose connection dropped) would never see the ones that passed.
    /// </summary>
    private readonly Dictionary<string, StringBuilder> _answers = new();

    public Subscription Subscribe(string taskId) => Add(_taskSubscribers, taskId);

    /// <summary>The live events of a job from now on; <see cref="Subscription.AnswerSoFar"/> has what came before of its answer.</summary>
    public Subscription SubscribeJob(string jobId) => Add(_jobSubscribers, jobId, jobId);

    public Subscription SubscribeAll()
    {
        var channel = Channel.CreateUnbounded<StreamEvent>(new UnboundedChannelOptions { SingleWriter = false, SingleReader = true });
        lock (_gate)
            _globalSubscribers.Add(channel);
        return new Subscription(this, null, "", channel, null);
    }

    private Subscription Add(Dictionary<string, List<Channel<StreamEvent>>> map, string key, string? jobId = null)
    {
        var channel = Channel.CreateUnbounded<StreamEvent>(new UnboundedChannelOptions { SingleWriter = false, SingleReader = true });
        string? answer;
        // Together, so each piece of the answer is either in the text or in the channel, never in both.
        lock (_gate)
        {
            if (!map.TryGetValue(key, out var list))
                map[key] = list = [];
            list.Add(channel);
            answer = jobId is not null && _answers.TryGetValue(jobId, out var text) ? text.ToString() : null;
        }
        return new Subscription(this, map, key, channel, answer);
    }

    public void Publish(StreamEvent e)
    {
        Channel<StreamEvent>[] targets;
        lock (_gate)
        {
            KeepAnswer(e);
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

    private void KeepAnswer(StreamEvent e)
    {
        if (e.JobId is null)
            return;
        if (e.Durable)
        {
            if (e.TaskId == e.JobId && JobEventTypes.IsTerminal(e.Type))
                _answers.Remove(e.JobId);
            return;
        }
        if (e.Type != EventTypes.AnswerDelta || e.Data.Deserialize<AnswerDelta>(CapatazJson.Options) is not { } delta)
            return;
        if (!_answers.TryGetValue(e.JobId, out var text))
            _answers[e.JobId] = text = new StringBuilder();
        if (delta.Reset)
            text.Clear();
        text.Append(delta.Text);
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
        Channel<StreamEvent> channel,
        string? answerSoFar) : IDisposable
    {
        /// <summary>The answer of the job as written until the subscription; null when none is being written.</summary>
        public string? AnswerSoFar => answerSoFar;

        public ChannelReader<StreamEvent> Reader => channel.Reader;

        public void Dispose() => hub.Unsubscribe(map, key, channel);
    }
}
