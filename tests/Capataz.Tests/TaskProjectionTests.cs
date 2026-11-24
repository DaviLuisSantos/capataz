using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Tasks;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class TaskProjectionTests
{
    private const string Id = "t1";
    private static readonly DateTimeOffset T0 = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    private static TaskEvent E(int seq, string type, object payload) =>
        new(seq, Id, seq, type, T0.AddSeconds(seq), JsonSerializer.SerializeToElement(payload, CapatazJson.Options));

    private static TaskEvent Created() =>
        E(1, EventTypes.TaskCreated, new TaskCreated("C:/repo", "fix it", "codex", "dotnet test", 600, "HEAD", "abc123"));

    [Fact]
    public void Empty_stream_has_no_state() => Assert.Null(TaskProjection.Fold([]));

    [Fact]
    public void Created_task_is_queued()
    {
        var s = TaskProjection.Fold([Created()])!;
        Assert.Equal(CapatazTaskStatus.Queued, s.Status);
        Assert.Equal("capataz/t1", s.Branch);
        Assert.Equal("abc123", s.BaseCommit);
        Assert.Equal(600, s.TimeoutSeconds);
        Assert.False(s.IsTerminal);
    }

    [Fact]
    public void Full_happy_path_folds_to_approved()
    {
        var tokens = new TokenUsage(100, 50, 0, 10, 2);
        var s = TaskProjection.Fold([
            Created(),
            E(2, EventTypes.WorktreeCreated, new WorktreeCreated("C:/data/wt/t1", "capataz/t1", "abc123")),
            E(3, EventTypes.WorkerStarted, new WorkerStarted("codex")),
            E(4, EventTypes.WorkerFinished, new WorkerFinished(0, tokens, 1234, false, false, "done")),
            E(5, EventTypes.ChangesCommitted, new ChangesCommitted("def456", ["a.cs"])),
            E(6, EventTypes.VerifyStarted, new VerifyStarted("dotnet test", "def456")),
            E(7, EventTypes.VerifyFinished, new VerifyFinished(true, 0, false, 5000, ["Passed!"])),
            E(8, EventTypes.TaskCompleted, new TaskCompleted(true)),
        ])!;

        Assert.Equal(CapatazTaskStatus.Approved, s.Status);
        Assert.Equal("verified and approved", s.Summary);
        Assert.True(s.IsTerminal);
        Assert.Equal(8, s.LastSeq);
        Assert.Equal(T0.AddSeconds(8), s.UpdatedAt);
        Assert.Equal("C:/data/wt/t1", s.WorktreePath);
        Assert.Equal(tokens, s.WorkerResult!.Tokens);
        Assert.Equal(110, s.WorkerResult.Tokens!.TotalTokens);
        Assert.Equal("def456", s.Changes!.Commit);
        Assert.True(s.Verification!.Passed);
    }

    [Theory]
    [InlineData(EventTypes.WorktreeCreated, CapatazTaskStatus.Running)]
    [InlineData(EventTypes.VerifyStarted, CapatazTaskStatus.Verifying)]
    public void Intermediate_events_move_status(string type, CapatazTaskStatus expected)
    {
        object payload = type == EventTypes.WorktreeCreated
            ? new WorktreeCreated("p", "b", "c")
            : new VerifyStarted("cmd", "c");
        Assert.Equal(expected, TaskProjection.Fold([Created(), E(2, type, payload)])!.Status);
    }

    [Fact]
    public void Failed_verification_folds_to_rejected()
    {
        var s = TaskProjection.Fold([
            Created(),
            E(2, EventTypes.VerifyFinished, new VerifyFinished(false, 1, false, 10, ["Failed!"])),
            E(3, EventTypes.TaskCompleted, new TaskCompleted(false)),
        ])!;
        Assert.Equal(CapatazTaskStatus.Rejected, s.Status);
        Assert.False(s.Verification!.Passed);
    }

    [Fact]
    public void Failed_and_cancelled_keep_reason()
    {
        var failed = TaskProjection.Fold([Created(), E(2, EventTypes.TaskFailed, new TaskFailed("interrupted"))])!;
        Assert.Equal(CapatazTaskStatus.Failed, failed.Status);
        Assert.Equal("interrupted", failed.Reason);

        var cancelled = TaskProjection.Fold([Created(), E(2, EventTypes.TaskCancelled, new TaskCancelled("by user"))])!;
        Assert.Equal(CapatazTaskStatus.Cancelled, cancelled.Status);
        Assert.Equal("by user", cancelled.Reason);
    }

    [Fact]
    public void Unknown_event_types_are_ignored_but_advance_seq()
    {
        var s = TaskProjection.Fold([Created(), E(2, "future.event", new { x = 1 })])!;
        Assert.Equal(CapatazTaskStatus.Queued, s.Status);
        Assert.Equal(2, s.LastSeq);
    }

    [Fact]
    public void Stream_must_start_with_task_created() =>
        Assert.Throws<InvalidOperationException>(() =>
            TaskProjection.Fold([E(1, EventTypes.WorkerStarted, new WorkerStarted("codex"))]));
}
