using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Streaming;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capataz.Tests;

public class ToolCallRecorderTests
{
    private static string Start(string id, string file = "a.cs") =>
        $$$"""{"type":"tool_call","callId":"{{{id}}}","tool":"read","input":{"file_path":"{{{file}}}"}}""";

    private static string End(string id, string status = "completed") =>
        $$"""{"type":"tool_result","callId":"{{id}}","status":"{{status}}"}""";

    private static ToolCallRecorder Create(TempDir dir, out DataPaths paths, TaskEventHub? hub = null)
    {
        paths = new DataPaths(dir.Path);
        return Build.ToolCallRecorder(paths, TimeProvider.System, NullLogger<ToolCallRecorder>.Instance, hub);
    }

    [Fact]
    public void Records_start_and_end_as_one_call_and_publishes_both()
    {
        using var dir = new TempDir();
        var hub = new TaskEventHub();
        var recorder = Create(dir, out _, hub);
        using var sub = hub.SubscribeJob("job1");

        using (var run = recorder.Begin("job1", "t1", "s1", ToolCallSource.Worker, "dsh"))
        {
            run.Feed(Start("c1"));
            run.Feed(End("c1"));
        }

        var page = recorder.Read("job1");
        Assert.True(page.Exists);
        var call = Assert.Single(page.Items);
        Assert.Equal(ToolCallState.Ok, call.State);
        Assert.Equal("a.cs", call.Target);
        Assert.Equal("s1", call.SubtaskId);
        Assert.Equal(2, page.LastSeq);
        Assert.Equal(2, call.Seq);
        Assert.NotNull(call.EndedAt);

        Assert.True(sub.Reader.TryRead(out var first));
        Assert.Equal(EventTypes.ToolCall, first.Type);
        Assert.False(first.Durable);
        Assert.Equal(ToolCallState.Running, first.Data.Deserialize<ToolCall>(CapatazJson.Options)!.State);
        Assert.True(sub.Reader.TryRead(out var second));
        Assert.Equal(ToolCallState.Ok, second.Data.Deserialize<ToolCall>(CapatazJson.Options)!.State);
    }

    [Fact]
    public void Failed_call_is_an_error_and_an_end_without_a_start_is_recorded_anyway()
    {
        using var dir = new TempDir();
        var recorder = Create(dir, out _);
        using (var run = recorder.Begin("job1", "t1", null, ToolCallSource.Repair, null))
        {
            run.Feed(Start("c1"));
            run.Feed(End("c1", "failed"));
            // The line of an end carries the tool and the target; its start was never fed.
            run.Feed("""{"type":"tool_call_update","callId":"c2","status":"completed","tool":"read"}""");
        }

        var items = recorder.Read("job1").Items;
        Assert.Equal(ToolCallState.Error, items.Single(c => c.Id.EndsWith(":c1")).State);
        Assert.All(items, c => Assert.Equal(ToolCallSource.Repair, c.Source));
    }

    [Fact]
    public async Task Four_runs_on_the_same_job_never_repeat_a_seq()
    {
        using var dir = new TempDir();
        var recorder = Create(dir, out _);

        var runs = Enumerable.Range(0, 4).Select(i => Task.Run(() =>
        {
            using var run = recorder.Begin("job1", $"t{i}", $"s{i}", ToolCallSource.Worker, "dsh");
            for (var k = 0; k < 50; k++)
            {
                run.Feed(Start($"c{k}", $"f{k}.cs"));
                run.Feed(End($"c{k}"));
            }
        })).ToArray();
        await Task.WhenAll(runs);

        var seqs = File.ReadLines(new DataPaths(dir.Path).ActivityLog("job1"))
            .Select(l => JsonDocument.Parse(l).RootElement.GetProperty("seq").GetInt64()).ToList();
        Assert.Equal(400, seqs.Count);
        Assert.Equal(seqs.Count, seqs.Distinct().Count());
        Assert.Equal(Enumerable.Range(1, 400).Select(i => (long)i), seqs.Order());

        var page = recorder.Read("job1");
        Assert.Equal(200, page.Items.Count);
        Assert.All(page.Items, c => Assert.Equal(ToolCallState.Ok, c.State));
        Assert.Equal(400, page.LastSeq);
    }

    [Fact]
    public void Seq_continues_from_the_file_after_a_restart_even_with_a_cut_last_line()
    {
        using var dir = new TempDir();
        var first = Create(dir, out var paths);
        using (var run = first.Begin("job1", "t1", null, ToolCallSource.Worker, null))
        {
            run.Feed(Start("c1"));
            run.Feed(End("c1"));
        }
        // The server died in the middle of a line.
        File.AppendAllText(paths.ActivityLog("job1"), """{"id":"t1:1:c9","seq":3,"taskId":"t1","sou""");

        var second = Create(dir, out _);
        using (var run = second.Begin("job1", "t2", null, ToolCallSource.Worker, null))
            run.Feed(Start("c1"));

        var page = second.Read("job1");
        // Seq 3 is the start of the call of t2, 4 its closing as unknown by Dispose; the cut line did not swallow either.
        Assert.Equal(4, page.LastSeq);
        Assert.Equal(2, page.Items.Count);
        Assert.Equal(ToolCallState.Unknown, page.Items[1].State);
        Assert.Equal(["t1", "t2"], page.Items.Select(c => c.TaskId));
    }

    private sealed class ClockAt(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public void A_task_id_reused_after_a_restart_keeps_the_earlier_calls()
    {
        using var dir = new TempDir();
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        foreach (var at in new[] { start, start.AddMinutes(1) })
        {
            var recorder = Build.ToolCallRecorder(new DataPaths(dir.Path), new ClockAt(at), NullLogger<ToolCallRecorder>.Instance);
            using var run = recorder.Begin("job1", "job1", "lead", ToolCallSource.Lead, null);
            run.Feed(Start("c1"));
            run.Feed(End("c1"));
        }

        Assert.Equal(2, Create(dir, out _).Read("job1").Items.Count);
    }

    [Fact]
    public void Read_skips_a_corrupted_line_and_an_incomplete_last_one()
    {
        using var dir = new TempDir();
        var recorder = Create(dir, out var paths);
        using (var run = recorder.Begin("job1", "t1", null, ToolCallSource.Worker, null))
        {
            run.Feed(Start("c1"));
            run.Feed(End("c1"));
        }
        var path = paths.ActivityLog("job1");
        File.WriteAllText(path, "garbage\n" + File.ReadAllText(path) + """{"id":"x","seq":9""");

        var page = recorder.Read("job1");
        var call = Assert.Single(page.Items);
        Assert.Equal(ToolCallState.Ok, call.State);
        Assert.Equal(2, page.LastSeq);
    }

    [Fact]
    public void Dispose_closes_running_calls_as_unknown_and_is_idempotent()
    {
        using var dir = new TempDir();
        var recorder = Create(dir, out _);
        var run = recorder.Begin("job1", "t1", null, ToolCallSource.Worker, null);
        run.Feed(Start("c1"));
        Assert.Equal(ToolCallState.Running, recorder.Read("job1").Items.Single().State);

        run.Dispose();
        run.Dispose();
        run.Feed(Start("c2")); // after Dispose nothing is recorded

        var page = recorder.Read("job1");
        var call = Assert.Single(page.Items);
        Assert.Equal(ToolCallState.Unknown, call.State);
        Assert.NotNull(call.EndedAt);
        Assert.Equal(2, page.LastSeq);
    }

    [Fact]
    public void A_running_call_of_a_run_that_is_not_alive_reads_as_unknown()
    {
        using var dir = new TempDir();
        var first = Create(dir, out _);
        var run = first.Begin("job1", "t1", null, ToolCallSource.Worker, null);
        run.Feed(Start("c1"));

        // Another process: the run above does not exist there.
        var restarted = Create(dir, out _);
        Assert.Equal(ToolCallState.Running, first.Read("job1").Items.Single().State);
        Assert.Equal(ToolCallState.Unknown, restarted.Read("job1").Items.Single().State);
        run.Dispose();
    }

    [Fact]
    public void Read_keeps_the_latest_calls_when_there_are_more_than_max()
    {
        using var dir = new TempDir();
        var recorder = Create(dir, out _);
        using (var run = recorder.Begin("job1", "t1", null, ToolCallSource.Worker, null))
            for (var k = 0; k < 10; k++)
            {
                run.Feed(Start($"c{k}"));
                run.Feed(End($"c{k}"));
            }

        var page = recorder.Read("job1", max: 3);
        Assert.True(page.Truncated);
        Assert.Equal(["c7", "c8", "c9"], page.Items.Select(c => c.Id.Split(':')[^1]));
    }

    [Fact]
    public void Without_a_job_id_the_task_id_is_the_key_and_a_missing_log_does_not_exist()
    {
        using var dir = new TempDir();
        var recorder = Create(dir, out var paths);
        using (var run = recorder.Begin(null, "t9", null, ToolCallSource.Answer, null))
            run.Feed(Start("c1"));

        Assert.True(File.Exists(paths.ActivityLog("t9")));
        Assert.True(recorder.Read("t9").Exists);
        Assert.False(recorder.Read("nope").Exists);
    }

    [Fact]
    public void A_failure_to_write_does_not_reach_the_worker()
    {
        using var dir = new TempDir();
        var recorder = Create(dir, out var paths);
        // A directory where the log should be makes every append fail.
        Directory.CreateDirectory(paths.ActivityLog("job1"));

        using var run = recorder.Begin("job1", "t1", null, ToolCallSource.Worker, null);
        var ex = Record.Exception(() => { run.Feed(Start("c1")); run.Feed(End("c1")); });
        Assert.Null(ex);
    }
}
