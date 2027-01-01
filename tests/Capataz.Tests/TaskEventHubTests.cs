using Capataz.Core.Events;
using Capataz.Core.Streaming;

namespace Capataz.Tests;

public class TaskEventHubTests
{
    private static StreamEvent Piece(string text, bool reset = false) =>
        StreamEvent.Transient("task", EventTypes.AnswerDelta, DateTimeOffset.UnixEpoch, new AnswerDelta(text, reset), "job", "answer");

    [Fact]
    public void Who_connects_in_the_middle_of_an_answer_gets_what_was_already_written()
    {
        var hub = new TaskEventHub();
        hub.Publish(Piece("dropped"));
        hub.Publish(Piece("", reset: true));
        hub.Publish(Piece("one, "));
        hub.Publish(Piece("two, "));

        using var late = hub.SubscribeJob("job");
        hub.Publish(Piece("three"));

        Assert.Equal("one, two, ", late.AnswerSoFar);
        Assert.True(late.Reader.TryRead(out var next));
        Assert.Equal("three", next.Data.GetProperty("text").GetString());
        Assert.False(late.Reader.TryRead(out _));

        // The answer of a job that ended is in the job: nothing is kept.
        hub.Publish(new StreamEvent("job", 9, JobEventTypes.JobCompleted, DateTimeOffset.UnixEpoch, default, "job", null, 9));
        using var after = hub.SubscribeJob("job");
        Assert.Null(after.AnswerSoFar);
    }
}
