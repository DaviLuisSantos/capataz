using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>The plan read while the lead streams it, and the root subtasks started before the lead finishes.</summary>
public sealed class StreamPlanTests
{
    private static string[] Fixture(string name) =>
        File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", name));

    private static Subtask S(string id, string worker = "fake", string[]? files = null, string[]? dependsOn = null) =>
        new(id, $"Title {id}", $"Do {id}", files ?? [$"{id}.txt"], dependsOn ?? [], "done", worker);

    private static (List<Subtask> Closed, List<int> At) FeedAll(PlanStreamParser parser, IEnumerable<string> lines)
    {
        var closed = new List<Subtask>();
        var at = new List<int>();
        var n = 0;
        foreach (var line in lines)
        {
            foreach (var s in parser.Feed(line))
            {
                closed.Add(s);
                at.Add(n);
            }
            n++;
        }
        return (closed, at);
    }

    [Fact]
    public void The_parser_closes_each_subtask_of_a_recorded_stream_in_order()
    {
        var lines = Fixture("claude-plan-stream.jsonl");
        var parser = new PlanStreamParser();

        var (closed, at) = FeedAll(parser, lines);

        Assert.Equal(["model", "api", "tests"], closed.Select(s => s.Id));
        Assert.False(parser.Atomic);
        Assert.Equal(3, parser.SubtasksStarted);
        Assert.Equal(1, parser.Documents); // the sub-agent's StructuredOutput is ignored
        // Each subtask closes before the stream ends, so it can start before the result line.
        var resultLine = Array.FindIndex(lines, l => l.Contains("\"type\": \"result\"", StringComparison.Ordinal));
        Assert.All(at, i => Assert.True(i < resultLine));
        Assert.True(at[0] < at[1] && at[1] < at[2]);
        var model = closed[0];
        Assert.Equal("Add a {Slug} type; keep \"quotes\" and ] brackets } inside strings.", model.Description);
        Assert.Equal(["src/Slug.cs"], model.Files);
        Assert.Equal(["Use invariant culture"], model.Decisions!);
        Assert.Equal(["model", "api"], closed[2].DependsOn);
    }

    [Fact]
    public void The_parser_gives_what_the_final_result_holds()
    {
        var lines = Fixture("claude-plan-stream.jsonl");
        var (closed, _) = FeedAll(new PlanStreamParser(), lines);

        var final = ClaudeLead.Parse(string.Join('\n', lines), 0, "", 10, lean: true);

        Assert.NotNull(final.Plan);
        Assert.Equal(final.Plan!.Subtasks.Count, closed.Count);
        for (var i = 0; i < closed.Count; i++)
            Assert.Null(EarlyDiscardReasons.Verdict(closed[i] with { DependsOn = [] },
                final.Plan with { Subtasks = [.. final.Plan.Subtasks.Select(s => s with { DependsOn = [] })] }));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(1000)]
    public void Synthetic_lines_round_trip_whatever_the_chunk_size(int chunk)
    {
        var plan = new Plan([S("a"), S("b", dependsOn: ["a"]) with { Description = "x \\ y \"z\" {[" }], "sum", false);
        var (closed, _) = FeedAll(new PlanStreamParser(), PlanStreamParser.SyntheticLines(FakeLead.SchemaOrderJson(plan), chunk));

        Assert.Equal(plan.Subtasks.Select(s => (s.Id, s.Description, string.Join(',', s.DependsOn), string.Join(',', s.Files))),
            closed.Select(s => (s.Id, s.Description, string.Join(',', s.DependsOn), string.Join(',', s.Files))));
    }

    [Fact]
    public void Raw_json_fragments_close_the_subtasks_like_stream_lines()
    {
        var plan = new Plan([S("a"), S("b", dependsOn: ["a"])], "sum", false);
        var json = FakeLead.SchemaOrderJson(plan);
        var parser = new PlanStreamParser();

        var closed = json.Chunk(7).SelectMany(piece => parser.FeedJson(new string(piece))).ToList();

        Assert.Equal(["a", "b"], closed.Select(s => s.Id));
        Assert.False(parser.Atomic);
        Assert.Equal(1, parser.Documents);
    }

    private sealed class SseHandler(IEnumerable<object> chunks) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    string.Concat(chunks.Select(c => $"data: {JsonSerializer.Serialize(c)}\n\n")), Encoding.UTF8, "text/event-stream"),
            });
    }

    [Theory]
    [InlineData("openrouter", true)]
    [InlineData("gemini", true)]
    [InlineData("openrouter", false)]
    public async Task A_rest_lead_passes_its_text_to_the_picker_only_with_StreamPlan(string name, bool streamPlan)
    {
        var pieces = FakeLead.SchemaOrderJson(new Plan([S("a"), S("b")], "sum", false)).Chunk(9).Select(c => new string(c)).ToList();
        var options = new CapatazOptions();
        options.Lead.StreamPlan = streamPlan;
        options.OpenRouter.Enabled = options.Gemini.Enabled = true;
        ILead lead;
        if (name == "gemini")
        {
            // The thought is not part of the plan: passed on, it would break the JSON.
            object Chunk(object part, string? finish) =>
                new { candidates = new[] { new { content = new { parts = new[] { part } }, finishReason = finish } } };
            var http = new HttpClient(new SseHandler(
                [Chunk(new { text = "thinking \"{", thought = true }, null), .. pieces.Select(p => Chunk(new { text = p }, null)),
                    Chunk(new { text = "" }, "STOP")]));
            lead = new GeminiLead(Build.GeminiClient(Options.Create(options), http, environment: _ => "key"), Options.Create(options));
        }
        else
        {
            object Chunk(object delta, string? finish) => new { choices = new[] { new { delta, finish_reason = finish } } };
            var http = new HttpClient(new SseHandler(
                [Chunk(new { reasoning = "thinking \"{" }, null), .. pieces.Select(p => Chunk(new { content = p }, null)),
                    Chunk(new { content = "" }, "stop")]));
            lead = new OpenRouterLead(Build.OpenRouterClient(Options.Create(options), http, environment: _ => "key"), Options.Create(options));
        }
        var picker = new EarlySubtaskPicker(["fake"]);
        var picked = new List<string>();

        var result = await lead.PlanAsync(
            new LeadRequest(".", "do it", ["fake"], null, null, OnLine: line =>
            {
                picked.AddRange(picker.Feed(line).Select(s => s.Id));
                return ValueTask.CompletedTask;
            }),
            CancellationToken.None);

        Assert.True(result.Plan is not null, result.Error);
        Assert.All(result.Plan.Subtasks, s => Assert.True(s.FilesGuessed));
        Assert.Equal(streamPlan ? ["a", "b"] : [], picked);
    }

    [Fact]
    public void Lines_that_are_not_stream_events_are_ignored()
    {
        var parser = new PlanStreamParser();

        Assert.Empty(parser.Feed("not json"));
        Assert.Empty(parser.Feed("{\"type\":\"stream_event\",\"event\":"));
        Assert.Empty(parser.Feed("{\"type\":\"assistant\",\"message\":{}}"));
        Assert.Null(parser.Atomic);
    }

    private static List<string> Picked(EarlySubtaskPicker picker, Plan plan, string[]? workers = null)
    {
        var picked = new List<string>();
        foreach (var line in PlanStreamParser.SyntheticLines(FakeLead.SchemaOrderJson(plan), 5))
            picked.AddRange(picker.Feed(line).Select(s => s.Id));
        return picked;
    }

    [Fact]
    public void Roots_start_once_a_second_subtask_begins()
    {
        var plan = new Plan([S("a"), S("b"), S("c", dependsOn: ["a"])]);
        var picker = new EarlySubtaskPicker(["fake"]);
        var first = new List<(string Id, int Started)>();

        foreach (var line in PlanStreamParser.SyntheticLines(FakeLead.SchemaOrderJson(plan), 5))
            foreach (var s in picker.Feed(line))
                first.Add((s.Id, picker.Started));

        Assert.Equal(["a", "b"], first.Select(f => f.Id));
        Assert.Equal(2, first[0].Started); // a waited for b to begin
    }

    [Fact]
    public void An_atomic_plan_starts_nothing() =>
        Assert.Empty(Picked(new EarlySubtaskPicker(["fake"]), new Plan([S("a"), S("b")], null, Atomic: true)));

    [Fact]
    public void A_single_subtask_plan_starts_nothing() =>
        Assert.Empty(Picked(new EarlySubtaskPicker(["fake"]), new Plan([S("a")])));

    [Fact]
    public void Nothing_starts_until_the_atomic_flag_is_written()
    {
        var picker = new EarlySubtaskPicker(["fake"]);
        // Subtasks first, flag last: the roots wait for the flag.
        var json = "{\"subtasks\":" + System.Text.Json.JsonSerializer.Serialize(new[] { S("a"), S("b") }, Capataz.Core.CapatazJson.Options);
        var lines = PlanStreamParser.SyntheticLines(json + ",\"atomic\":false}", 9);
        var picked = new List<(string Id, int Line)>();
        for (var i = 0; i < lines.Count; i++)
            picked.AddRange(picker.Feed(lines[i]).Select(s => (s.Id, i)));

        Assert.Equal(["a", "b"], picked.Select(p => p.Id));
        // Both start together, on the line that wrote the flag, after both had closed.
        Assert.Single(picked.Select(p => p.Line).Distinct());
    }

    [Fact]
    public void Subtasks_that_wait_share_files_or_are_invalid_do_not_start()
    {
        var plan = new Plan(
        [
            S("a", files: ["src/"]),
            S("b", files: ["src/B.cs"]),          // inside a's folder: the validator orders it after a
            S("c", dependsOn: ["a"]),
            S("d", worker: "not-allowed"),
            S("integration"),
            S("e") with { Acceptance = "" },
            S("f"),
            S("a"),                                // a repeated id never starts twice
        ]);

        Assert.Equal(["a", "f"], Picked(new EarlySubtaskPicker(["fake"]), plan));
    }

    [Fact]
    public void The_verdict_keeps_only_an_unchanged_root()
    {
        var a = S("a");
        Assert.Null(EarlyDiscardReasons.Verdict(a, new Plan([a, S("b")])));
        Assert.Equal(EarlyDiscardReasons.Changed, EarlyDiscardReasons.Verdict(a, new Plan([a with { Description = "other" }, S("b")])));
        Assert.Equal(EarlyDiscardReasons.Changed, EarlyDiscardReasons.Verdict(a, new Plan([a with { Worker = "codex" }, S("b")])));
        Assert.Equal(EarlyDiscardReasons.Vanished, EarlyDiscardReasons.Verdict(a, new Plan([S("b"), S("c")])));
        Assert.Equal(EarlyDiscardReasons.NotRoot, EarlyDiscardReasons.Verdict(a, new Plan([S("b"), a with { DependsOn = ["b"] }])));
        Assert.Equal(EarlyDiscardReasons.WholeJob, EarlyDiscardReasons.Verdict(a, new Plan([a])));
        Assert.Equal(EarlyDiscardReasons.WholeJob, EarlyDiscardReasons.Verdict(a, new Plan([a, S("b")], null, Atomic: true)));
    }

    // --- The job flow, with the real scheduler and fake workers ---

    private static async Task<bool> ScheduledAsync(CoreHarness h, string jobId, string subtaskId) =>
        (await h.Store.ReadJobAsync(jobId)).Any(e =>
            e.Type == JobEventTypes.SubtaskScheduled && e.GetPayload<SubtaskScheduled>().SubtaskId == subtaskId);

    private static async Task<List<T>> PayloadsAsync<T>(CoreHarness h, string jobId, string type) =>
        (await h.Store.ReadJobAsync(jobId)).Where(e => e.Type == type).Select(e => e.GetPayload<T>()).ToList();

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_root_kept_by_the_final_plan_runs_once_and_before_the_plan_is_done()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Lead.StreamPlan = true;
        var plan = new Plan([S("a"), S("b", dependsOn: ["a"])]);
        var lead = new FakeLead().EnqueueStreamed(plan);
        var (jobId, job) = await h.CreateJobAsync(repo);
        // The lead stays open until the early subtask has finished: it ran while the plan was still being written.
        lead.AfterStream = async _ => Assert.True(await h.WaitUntilAsync(async () =>
            (await h.Store.ReadJobAsync(jobId)).Any(e => e.SubtaskId == "a" && e.Type == Capataz.Core.Events.EventTypes.TaskCompleted)));

        await h.CreateJobRunner(lead).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var events = (await h.Store.ReadJobAsync(jobId)).ToList();
        var dispatched = Assert.Single(await PayloadsAsync<EarlySubtaskDispatched>(h, jobId, JobEventTypes.PlanEarlyDispatched));
        Assert.Equal("a", dispatched.Subtask.Id);
        Assert.Empty(await PayloadsAsync<EarlySubtaskDiscarded>(h, jobId, JobEventTypes.PlanEarlyDiscarded));
        var created = Assert.Single(await PayloadsAsync<PlanCreated>(h, jobId, JobEventTypes.PlanCreated));
        Assert.Equal(["a"], created.EarlySubtasks!);
        Assert.Equal(dispatched.ElapsedMs, created.FirstSubtaskMs);
        Assert.Single(await PayloadsAsync<SubtaskScheduled>(h, jobId, JobEventTypes.SubtaskScheduled), s => s.SubtaskId == "a");
        Assert.True(events.FindIndex(e => e.Type == JobEventTypes.SubtaskScheduled) < events.FindIndex(e => e.Type == JobEventTypes.PlanCreated));

        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.All(state.Subtasks, s => Assert.Equal(SubtaskStatus.Succeeded, s.Status));
        Assert.Equal(["a", "b"], state.Subtasks.Select(s => s.Id));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_root_the_final_plan_changed_is_cancelled_and_run_again()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Lead.StreamPlan = true;
        var streamed = new Plan([S("a", worker: "fake-slow"), S("b", dependsOn: ["a"])]);
        var final = new Plan([S("a"), S("b", dependsOn: ["a"])]);
        var lead = new FakeLead().EnqueueStreamed(streamed, final);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = ["fake", "fake-slow"] });
        lead.AfterStream = async _ => Assert.True(await h.WaitUntilAsync(() => ScheduledAsync(h, jobId, "a")));

        await h.CreateJobRunner(lead).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var discarded = Assert.Single(await PayloadsAsync<EarlySubtaskDiscarded>(h, jobId, JobEventTypes.PlanEarlyDiscarded));
        Assert.Equal(("a", EarlyDiscardReasons.Changed), (discarded.SubtaskId, discarded.Reason));
        var scheduled = (await PayloadsAsync<SubtaskScheduled>(h, jobId, JobEventTypes.SubtaskScheduled)).Where(s => s.SubtaskId == "a").ToList();
        Assert.Equal(["fake-slow", "fake"], scheduled.Select(s => s.Worker));
        Assert.Null(Assert.Single(await PayloadsAsync<PlanCreated>(h, jobId, JobEventTypes.PlanCreated)).EarlySubtasks);

        var state = JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);
        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.Equal("fake", state.Subtasks.Single(s => s.Id == "a").Worker);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task An_invalid_final_plan_cancels_the_early_roots_and_deletes_their_branches()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Lead.StreamPlan = true;
        var streamed = new Plan([S("a", worker: "fake-slow"), S("b")]);
        var invalid = new Plan([S("a", worker: "fake-slow"), S("b", dependsOn: ["ghost"])]);
        var lead = new FakeLead().EnqueueStreamed(streamed, invalid).EnqueueError("still no plan");
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = ["fake", "fake-slow"] });
        lead.AfterStream = async _ => Assert.True(await h.WaitUntilAsync(() => ScheduledAsync(h, jobId, "a")));

        await h.CreateJobRunner(lead).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        Assert.Equal(2, lead.Calls);
        var discarded = await PayloadsAsync<EarlySubtaskDiscarded>(h, jobId, JobEventTypes.PlanEarlyDiscarded);
        Assert.Equal(["a", "b"], discarded.Select(d => d.SubtaskId).Order());
        Assert.All(discarded, d => Assert.Equal(EarlyDiscardReasons.PlanInvalid, d.Reason));
        foreach (var id in new[] { "a", "b" })
            Assert.False(await h.Worktrees.BranchExistsAsync(repo.Path, JobScheduler.BranchName(jobId, id)), $"branch of {id} is left");

        var state = JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);
        Assert.Equal(JobStatus.Failed, state.Status);
        Assert.StartsWith("plan rejected", state.Reason);
        Assert.Empty(state.Subtasks);
        // The slow early run was really stopped.
        var events = (await h.Store.ReadJobAsync(jobId)).ToList();
        Assert.Contains(events, e => e.SubtaskId == "a" && e.Type == Capataz.Core.Events.EventTypes.TaskCancelled);
    }
}
