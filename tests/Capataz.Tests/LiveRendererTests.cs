using System.Text.Json;
using Capataz.Cli;
using Capataz.Core.Events;

namespace Capataz.Tests;

public class LiveRendererTests
{
    private static SseFrame Frame(string type, string data)
    {
        using var doc = JsonDocument.Parse($$"""{"jobId":"j1","taskId":"t1","subtaskId":"s1","type":"{{type}}","data":{{data}}}""");
        return new SseFrame(null, type, doc.RootElement.Clone());
    }

    private static string Render(string type, string data)
    {
        var output = new StringWriter();
        new LiveRenderer(output, live: true).Render(Frame(type, data));
        return output.ToString();
    }

    [Theory]
    [InlineData("""{"step":12,"tool":"read","target":"scripts/status.ts","scope":null,"description":null}""", "s1 passo 12 - lendo scripts/status.ts |")]
    [InlineData("""{"step":2,"tool":"grep","target":"TODO","scope":"src"}""", "s1 passo 2 - buscando \"TODO\" em src |")]
    [InlineData("""{"tool":"glob","target":"**/*.cs"}""", "s1 listando **/*.cs |")]
    [InlineData("""{"step":3,"tool":"pwsh","target":"git log","description":"Ver historico"}""", "s1 passo 3 - Ver historico |")]
    [InlineData("""{"step":4,"tool":"bash","target":"ls","description":null}""", "s1 passo 4 - executando comando |")]
    [InlineData("""{"step":5,"tool":"todo_write"}""", "s1 passo 5 - todo_write |")]
    public void Worker_activity_updates_the_status_line(string data, string expected) =>
        Assert.Contains(expected, Render(EventTypes.WorkerActivity, data));

    [Fact]
    public void Job_created_shows_the_decision_line()
    {
        using var doc = JsonDocument.Parse("""{"type":"job.created","payload":{"baseRef":"HEAD","decision":{"question":false,"worker":"codex","model":null,"effort":"high","plan":true,"reason":"r","source":"haiku"}}}""");
        var output = new StringWriter();

        new LiveRenderer(output, live: false).Render(new SseFrame("1", JobEventTypes.JobCreated, doc.RootElement.Clone()));

        Assert.Equal("alteração · codex high · plano", output.ToString().TrimEnd());
    }

    [Fact]
    public void A_partial_subtask_says_what_is_left()
    {
        using var doc = JsonDocument.Parse("""{"subtaskId":"s1","type":"task.completed","payload":{"approved":true,"partial":"items 2 and 3"}}""");
        var output = new StringWriter();

        new LiveRenderer(output, live: false).Render(new SseFrame("1", EventTypes.TaskCompleted, doc.RootElement.Clone()));

        Assert.Equal("[s1] done: approved (partial: items 2 and 3)", output.ToString().TrimEnd());
    }

    [Theory]
    [InlineData(JobEventTypes.JobAccepted, """{"request":{"prompt":"p"}}""", "job accepted: preparing")]
    [InlineData(JobEventTypes.JobResumed, """{"reusedSubtasks":["s1","s2"]}""", "job resumed (kept 2 subtask(s))")]
    [InlineData(JobEventTypes.JobSyncStarted, "{}", "syncing with the base")]
    [InlineData(JobEventTypes.JobSynced, """{"baseRef":"main","baseCommit":"b","integrationCommit":"0123456789abcdef","repaired":true,"verified":true}""",
        "synced with main (0123456789), repaired, verified")]
    [InlineData(JobEventTypes.JobAutoMerge, """{"status":"merged","branch":"capataz/j1","commit":"c","message":null}""", "auto merge: merged (capataz/j1)")]
    [InlineData(JobEventTypes.JobMerged, """{"commit":"0123456789abcdef","source":"cli"}""", "merged (0123456789) via cli")]
    [InlineData(JobEventTypes.JobDiscarded, """{"deleted":["capataz/j1","capataz/j1-s1"]}""", "discarded: capataz/j1, capataz/j1-s1")]
    [InlineData(JobEventTypes.PlanApproved, """{"workers":{"s1":"codex"}}""", "plan approved (workers: s1=codex)")]
    [InlineData(JobEventTypes.CriticFinished, """{"review":{"approved":false,"summary":"bad","findings":[{"severity":"high","file":"a.cs","message":"leak"}]},"skipped":null}""",
        "critic requested changes (1 finding(s)): bad\n  [high] a.cs: leak")]
    [InlineData(JobEventTypes.CriticFinished, """{"review":{"approved":true,"summary":"","findings":[]},"skipped":"no budget"}""", "critic skipped: no budget")]
    [InlineData(JobEventTypes.JobEscalated, """{"newJobId":"j2","reason":"failed"}""", "replanejado: segue o job j2 (failed)")]
    public void New_job_events_are_rendered_as_milestones(string type, string payload, string expected)
    {
        using var doc = JsonDocument.Parse($$"""{"type":"{{type}}","payload":{{payload}}}""");
        var output = new StringWriter();

        new LiveRenderer(output, live: false).Render(new SseFrame("1", type, doc.RootElement.Clone()));

        Assert.Equal(expected, output.ToString().ReplaceLineEndings("\n").TrimEnd());
    }

    [Fact]
    public void Event_renderer_describes_the_critic_start()
    {
        using var doc = JsonDocument.Parse("""{"type":"critic.started","payload":{"provider":"codex","model":"gpt"}}""");
        var output = new StringWriter();

        new EventRenderer(output).Render(new SseFrame("1", JobEventTypes.CriticStarted, doc.RootElement.Clone()));

        Assert.Equal("critic reviewing with codex (gpt)", output.ToString().TrimEnd());
    }

    [Fact]
    public void Answer_deltas_are_written_as_running_text()
    {
        var output = new StringWriter();
        var renderer = new LiveRenderer(output, live: true);

        renderer.Render(Frame(EventTypes.AnswerDelta, """{"text":"Ola, ","reset":false}"""));
        renderer.Render(Frame(EventTypes.AnswerDelta, """{"text":"mundo","reset":false}"""));

        Assert.Equal("Ola, mundo", output.ToString());
        Assert.True(renderer.AnswerShown);
    }

    [Fact]
    public void A_reset_delta_starts_a_new_attempt_on_a_fresh_line()
    {
        var output = new StringWriter();
        var renderer = new LiveRenderer(output, live: false);

        renderer.Render(Frame(EventTypes.AnswerDelta, """{"text":"a","reset":false}"""));
        renderer.Render(Frame(EventTypes.AnswerDelta, """{"text":"","reset":true}"""));
        renderer.Render(Frame(EventTypes.AnswerDelta, """{"text":"b","reset":false}"""));

        Assert.Equal("a\n[nova tentativa]\nb", output.ToString().ReplaceLineEndings("\n"));
    }

    [Fact]
    public void A_milestone_after_the_answer_starts_on_its_own_line()
    {
        using var doc = JsonDocument.Parse("""{"type":"job.failed","payload":{"reason":"x"}}""");
        var output = new StringWriter();
        var renderer = new LiveRenderer(output, live: false);

        renderer.Render(Frame(EventTypes.AnswerDelta, """{"text":"resposta","reset":false}"""));
        renderer.Render(new SseFrame("1", JobEventTypes.JobCancelled, doc.RootElement.Clone()));

        Assert.StartsWith("resposta\n", output.ToString().ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Without_deltas_the_answer_is_not_marked_as_shown()
    {
        var renderer = new LiveRenderer(new StringWriter(), live: true);

        renderer.Render(Frame(EventTypes.WorkerActivity, """{"tool":"read","target":"a"}"""));

        Assert.False(renderer.AnswerShown);
    }

    [Fact]
    public void Worker_output_is_ignored() =>
        Assert.Empty(Render(EventTypes.WorkerOutput, """{"stream":"stdout","line":"x"}"""));
}
