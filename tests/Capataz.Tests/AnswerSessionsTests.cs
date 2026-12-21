using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class AnswerSessionsTests
{
    [Fact]
    public void Find_returns_the_session_of_a_successful_answer()
    {
        var found = AnswerSessions.Find(Run("t1", "s1"));

        Assert.Equal(new AnswerSession("s1", "dir", "key", "claude"), found);
    }

    [Fact]
    public void Find_ignores_a_compacted_run()
    {
        Assert.Null(AnswerSessions.Find(Run("t1", "s1", compacted: true)));
    }

    [Fact]
    public void Find_takes_the_last_successful_run()
    {
        TaskEvent[] events = [.. Run("t1", "s1"), .. Run("t2", "s2"), .. Run("t3", "s3", succeeded: false)];

        Assert.Equal("s2", AnswerSessions.Find(events)?.SessionId);
    }

    [Fact]
    public void Key_changes_with_every_input_but_not_with_the_order_of_the_mcp_servers()
    {
        var key = AnswerSessions.Key(true, ["a", "b"], "c1", "context");

        Assert.Equal(key, AnswerSessions.Key(true, ["b", "a"], "c1", "context"));
        Assert.NotEqual(key, AnswerSessions.Key(false, ["a", "b"], "c1", "context"));
        Assert.NotEqual(key, AnswerSessions.Key(true, ["a"], "c1", "context"));
        Assert.NotEqual(key, AnswerSessions.Key(true, ["a", "b"], "c2", "context"));
        Assert.NotEqual(key, AnswerSessions.Key(true, ["a", "b"], "c1", "other"));
    }

    [Fact]
    public void Resumed_question_carries_the_read_only_marker_and_a_message_does_not()
    {
        var question = SubtaskPrompt.BuildResumed("why?", question: true);
        var message = SubtaskPrompt.BuildResumed("hi", question: false);

        Assert.StartsWith("## Question", question);
        Assert.EndsWith(WorkerPrompts.ReadOnly, question);
        Assert.StartsWith("## Message", message);
        Assert.False(WorkerPrompts.IsReadOnly(message));
    }

    private static TaskEvent[] Run(string task, string session, bool compacted = false, bool succeeded = true)
    {
        var started = Event(task, EventTypes.WorkerStarted, new WorkerStarted("claude"));
        var finished = Event(task, EventTypes.WorkerFinished, new WorkerFinished(0, null, 1, false, false, "ok",
            SessionId: session, SessionDir: "dir", SessionKey: "key", SessionCompacted: compacted));
        return succeeded
            ? [started, finished, Event(task, EventTypes.TaskCompleted, new TaskCompleted(true))]
            : [started, finished, Event(task, EventTypes.TaskFailed, new TaskFailed("boom"))];
    }

    private static TaskEvent Event<T>(string task, string type, T payload) =>
        new(0, task, 0, type, default, JsonSerializer.SerializeToElement(payload, CapatazJson.Options), "job", "answer");
}
