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
    [InlineData("""{"step":12,"tool":"read","target":"scripts/status.ts","scope":null,"description":null}""", "s1 step 12 - reading scripts/status.ts |")]
    [InlineData("""{"step":2,"tool":"grep","target":"TODO","scope":"src"}""", "s1 step 2 - searching \"TODO\" in src |")]
    [InlineData("""{"tool":"glob","target":"**/*.cs"}""", "s1 listing **/*.cs |")]
    [InlineData("""{"step":3,"tool":"pwsh","target":"git log","description":"Ver historico"}""", "s1 step 3 - Ver historico |")]
    [InlineData("""{"step":4,"tool":"bash","target":"ls","description":null}""", "s1 step 4 - running a command |")]
    [InlineData("""{"step":5,"tool":"todo_write"}""", "s1 step 5 - todo_write |")]
    public void Worker_activity_updates_the_status_line(string data, string expected) =>
        Assert.Contains(expected, Render(EventTypes.WorkerActivity, data));

    [Fact]
    public void A_review_with_a_blocking_finding_is_not_shown_as_approved()
    {
        using var doc = JsonDocument.Parse("""{"review":{"approved":true,"findings":[{"severity":"blocking"}]},"commit":"c1"}""");

        Assert.Contains("rejected (1 blocking", EventRenderer.Describe(JobEventTypes.TextFinished, doc.RootElement));
    }

    [Fact]
    public void Job_created_shows_the_decision_line()
    {
        using var doc = JsonDocument.Parse("""{"type":"job.created","payload":{"baseRef":"HEAD","decision":{"question":false,"worker":"codex","model":null,"effort":"high","plan":true,"reason":"r","source":"haiku"}}}""");
        var output = new StringWriter();

        new LiveRenderer(output, live: false).Render(new SseFrame("1", JobEventTypes.JobCreated, doc.RootElement.Clone()));

        Assert.Equal("change · codex high · plan", output.ToString().TrimEnd());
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
    [InlineData(JobEventTypes.JobEscalated, """{"newJobId":"j2","reason":"failed"}""", "replanned: following job j2 (failed)")]
    public void New_job_events_are_rendered_as_milestones(string type, string payload, string expected)
    {
        using var doc = JsonDocument.Parse($$"""{"type":"{{type}}","payload":{{payload}}}""");
        var output = new StringWriter();

        new LiveRenderer(output, live: false).Render(new SseFrame("1", type, doc.RootElement.Clone()));

        Assert.Equal(expected, output.ToString().ReplaceLineEndings("\n").TrimEnd());
    }

    [Fact]
    public void A_job_waiting_for_quota_says_whose_it_is()
    {
        using var doc = JsonDocument.Parse("""{"type":"plan.waiting","payload":{"lead":"claude","reason":"quota","until":null}}""");
        var output = new StringWriter();

        new LiveRenderer(output, live: false).Render(new SseFrame("1", JobEventTypes.PlanWaiting, doc.RootElement.Clone()));

        Assert.Equal("waiting for claude's quota to come back", output.ToString().TrimEnd());
    }

    [Fact]
    public void A_subtask_waiting_for_quota_says_whose_it_is()
    {
        using var doc = JsonDocument.Parse("""{"subtaskId":"s1","type":"subtask.waiting","payload":{"subtaskId":"s1","worker":"codex","reason":"quota","until":null}}""");
        var output = new StringWriter();

        new LiveRenderer(output, live: false).Render(new SseFrame("1", JobEventTypes.SubtaskWaiting, doc.RootElement.Clone()));

        Assert.Equal("[s1] waiting for codex's quota to come back", output.ToString().TrimEnd());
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

        Assert.Equal("a\n[new attempt]\nb", output.ToString().ReplaceLineEndings("\n"));
    }

    [Fact]
    public void After_a_reconnection_only_the_rest_of_the_answer_is_written()
    {
        var output = new StringWriter();
        var renderer = new LiveRenderer(output, live: false);

        renderer.Render(Frame(EventTypes.AnswerDelta, """{"text":"one, ","reset":false}"""));
        renderer.Render(Frame(EventTypes.AnswerDelta, """{"text":"one, two, ","reset":true}"""));
        renderer.Render(Frame(EventTypes.AnswerDelta, """{"text":"three","reset":false}"""));

        Assert.Equal("one, two, three", output.ToString());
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_pending_question_says_how_to_reply_and_that_the_job_waits_for_the_user(bool live)
    {
        // A durable event: its content is in "payload" (Frame builds the transient ones, with "data").
        using var doc = JsonDocument.Parse("""{"jobId":"j1","subtaskId":"s1","type":"worker.question.asked","payload":{"questionId":"q1","subtaskId":"s1","question":"A or B?","options":["A","B"]}}""");
        var output = new StringWriter();

        new LiveRenderer(output, live).Render(new SseFrame("1", JobEventTypes.WorkerQuestionAsked, doc.RootElement.Clone()));

        var text = output.ToString();
        Assert.Contains("s1 asked [q1]: A or B? (options: A | B)", text);
        Assert.Contains("capataz reply j1 \"<answer>\" --question q1", text);
        // The status line only exists on a real console.
        Assert.Equal(live, text.Contains("waiting for you |"));
    }

    [Fact]
    public void A_checkout_that_changed_during_a_run_lists_the_files()
    {
        using var doc = JsonDocument.Parse("""{"subtaskId":"s1","type":"checkout.changed","payload":{"worker":"codex","files":["a.cs","src/b.cs"],"total":5,"subtaskId":"s1"}}""");
        var output = new StringWriter();

        new LiveRenderer(output, live: false).Render(new SseFrame("1", EventTypes.CheckoutChanged, doc.RootElement.Clone()));

        Assert.Equal("[s1] your checkout changed while codex was running: a.cs, src/b.cs (and 3 more)", output.ToString().TrimEnd());
    }

    [Fact]
    public void Worker_output_is_ignored() =>
        Assert.Empty(Render(EventTypes.WorkerOutput, """{"stream":"stdout","line":"x"}"""));

    [Fact]
    public void The_route_shadow_record_prints_nothing()
    {
        var type = Capataz.Core.Routing.EventStoreRouteShadowSink.EventType;
        using var doc = JsonDocument.Parse("{}");

        Assert.Null(EventRenderer.Describe(type, doc.RootElement));
        Assert.Empty(Render(type, """{"action":"Triage"}"""));
    }

    /// <summary>Every event type the server declares (EventTypes and JobEventTypes constants).</summary>
    public static TheoryData<string> AllEventTypes()
    {
        var data = new TheoryData<string>();
        foreach (var holder in new[] { typeof(EventTypes), typeof(JobEventTypes) })
            foreach (var f in holder.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                if (f is { IsLiteral: true } && f.FieldType == typeof(string))
                    data.Add((string)f.GetRawConstantValue()!);
        return data;
    }

    [Theory]
    [MemberData(nameof(AllEventTypes))]
    public void Every_event_type_has_a_cli_rendering_decision(string type)
    {
        using var doc = JsonDocument.Parse("{}");
        var line = EventRenderer.Describe(type, doc.RootElement);

        // Either deliberately silent, or a line of its own (the raw type is the fallback for an unknown event).
        if (EventRenderer.Silent.Contains(type))
            Assert.Null(line);
        else
            Assert.True(line is not null && line != type, $"'{type}' has no line in EventRenderer.Describe and is not in EventRenderer.Silent");

        var decisions = new[] { LiveRenderer.Milestones.Contains(type), LiveRenderer.StatusOnly.Contains(type), EventRenderer.Silent.Contains(type) };
        Assert.True(decisions.Count(d => d) == 1,
            $"'{type}' must be in exactly one of LiveRenderer.Milestones, LiveRenderer.StatusOnly or EventRenderer.Silent");
    }

    [Theory]
    [InlineData(JobEventTypes.JobDeferred, """{"reason":"no_idle_quota"}""", "job deferred: waiting for idle quota")]
    [InlineData(JobEventTypes.JobDeferred, """{"reason":"busy"}""", "job deferred: waiting for the running work to finish")]
    [InlineData(JobEventTypes.JobAdmitted, """{"reason":"max_wait","waitedSeconds":95}""", "job admitted after 1m35s (max_wait)")]
    [InlineData(JobEventTypes.RaceStarted, """{"contestants":[{"subtaskId":"s1","worker":"codex","family":"openai"},{"subtaskId":"s2","worker":"dsh","family":"deepseek"}]}""",
        "race started: codex (openai), dsh (deepseek)")]
    [InlineData(JobEventTypes.RepairFinished, """{"target":"s1","rung":2,"attempt":1,"succeeded":false,"worker":"claude","costUsd":0.5,"durationMs":10,"reason":"tests\nstill fail"}""",
        "repair rung 2 failed, $0.5000: tests still fail")]
    [InlineData(JobEventTypes.EscalationStarted, """{"target":"s1","fromRung":1,"toRung":2,"worker":"claude"}""", "escalating s1 from rung 1 to rung 2 (claude)")]
    [InlineData(JobEventTypes.BudgetWarning, """{"kind":"money","used":8,"limit":10,"fraction":0.8}""", "budget warning (money): 8 of 10 (80%)")]
    [InlineData(EventTypes.DependenciesSynced, """{"directory":"web","command":"npm install","succeeded":false,"exitCode":1,"timedOut":false,"durationMs":5,"outputTail":[]}""",
        "dependency sync failed in web (exit 1)")]
    public void Newer_events_are_live_milestones(string type, string payload, string expected)
    {
        using var doc = JsonDocument.Parse($$"""{"type":"{{type}}","payload":{{payload}}}""");
        var output = new StringWriter();

        new LiveRenderer(output, live: false).Render(new SseFrame("1", type, doc.RootElement.Clone()));

        Assert.Equal(expected, output.ToString().ReplaceLineEndings("\n").TrimEnd());
    }

    [Fact]
    public void Quota_readings_and_status_only_events_print_nothing_live()
    {
        foreach (var type in new[] { EventTypes.QuotaRead, EventTypes.WorkerStarted, JobEventTypes.CriticStarted })
        {
            using var doc = JsonDocument.Parse("""{"type":"x","payload":{"source":"claude","worker":"codex","provider":"codex"}}""");
            var output = new StringWriter();
            new LiveRenderer(output, live: false).Render(new SseFrame("1", type, doc.RootElement.Clone()));
            Assert.Empty(output.ToString());
        }
    }

    [Fact]
    public void Worker_finished_shows_the_step_limit_and_the_quota_move()
    {
        using var doc = JsonDocument.Parse("""{"type":"worker.finished","payload":{"exitCode":1,"durationMs":2000,"timedOut":false,"cancelled":false,"estimatedCostUsd":0.25,"stepLimitHit":true,"quota":{"source":"claude","fiveHourBefore":0.41,"fiveHourAfter":0.43}}}""");
        var output = new StringWriter();

        new EventRenderer(output).Render(new SseFrame("1", EventTypes.WorkerFinished, doc.RootElement.Clone()));

        Assert.Equal("worker finished (exit 1, $0.2500, 2s, step limit, 5h 41%->43%)", output.ToString().TrimEnd());
    }
}
