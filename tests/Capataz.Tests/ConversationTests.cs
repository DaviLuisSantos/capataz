using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>The earlier conversation of a continuation: what it holds, its limit, and how it reaches the workers.</summary>
public class ConversationTests
{
    private static readonly TimeSpan TestTimeout = TestTimeouts.Flow;
    private const string Marker = "[... earlier text cut]";
    private const string List = "1. fix #64\n2. fix #65\n3. fix #66\n4. fix #68";

    /// <summary>A completed earlier job with the final message of each of its subtasks.</summary>
    private static async Task<string> EarlierAsync(
        CoreHarness h, TempGitRepo repo, string prompt, (string Subtask, string Message)[] answers,
        string? continuesFrom = null, bool question = true)
    {
        var (jobId, _) = await h.CreateJobAsync(repo, prompt: prompt, configure: j => j with
        {
            Question = question, SkipPlan = true, ContinuesFrom = continuesFrom,
        });
        foreach (var (subtask, message) in answers)
            await h.Store.AppendAsync($"{jobId}-{subtask}", EventTypes.WorkerFinished,
                new WorkerFinished(0, null, 1, false, false, message, null, false), new EventScope(jobId, subtask));
        await h.Store.AppendAsync(jobId, JobEventTypes.JobCompleted,
            new JobCompleted(false, [.. answers.Select(a => a.Subtask).Distinct()], [], null, null), new EventScope(jobId, null));
        return jobId;
    }

    private static Task<Conversation?> BuildAsync(CoreHarness h, string? id, int maxChars = 60000) =>
        ConversationBuilder.BuildAsync(h.Store, id, maxChars, CancellationToken.None).WaitAsync(TestTimeout);

    [Theory]
    [InlineData("no-plan")]
    [InlineData("planned")]
    [InlineData("question")]
    public async Task A_list_at_the_end_of_a_long_answer_reaches_the_worker(string path)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var earlier = await EarlierAsync(h, repo, "What is pending?", [("main", new string('~', 10_000) + "\n" + List)]);
        var question = path == "question";
        var planned = path == "planned";
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Go ahead", configure: j => j with
        {
            ContinuesFrom = earlier, Question = question, SkipPlan = !planned,
            AllowedWorkers = [question ? "fake-noop" : "fake"],
        });
        var lead = new FakeLead();
        if (planned)
            lead.Enqueue(new Plan([new Subtask("main", "Fix", "Fix the items", ["a.txt"], [], "done", "fake")]));

        await h.CreateJobRunner(lead).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var prompt = (await h.SubtaskEventsAsync(jobId, "main"))
            .Single(e => e.Type == EventTypes.TaskCreated).GetPayload<TaskCreated>().Prompt;
        Assert.Contains(List, prompt);
        Assert.Equal(10_000, prompt.Count(c => c == '~'));
        Assert.Contains("What is pending?", prompt);
        Assert.Contains(WorkerStatus.Instruction, prompt);
        Assert.EndsWith(question ? WorkerPrompts.ReadOnly : WorkerPrompts.EditOnly, prompt);
        Assert.Equal(question, WorkerPrompts.IsReadOnly(prompt));
        var state = JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);
        if (planned)
            Assert.Contains(List, Assert.Single(lead.Requests).Prompt);
        else
            Assert.Equal("Go ahead", Assert.Single(state.Plan!.Subtasks).Description);
    }

    [Theory]
    [InlineData("exit 1", null, RepairKind.SubtaskBuild)]
    [InlineData(null, "exit 1", RepairKind.IntegrationTest)]
    public async Task A_repair_receives_the_earlier_conversation(string? buildCommand, string? testCommand, RepairKind kind)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.VerifyOnlyAtEnd = false;
        var earlier = await EarlierAsync(h, repo, "What is pending?", [("main", List)]);
        var (jobId, job) = await h.CreateJobAsync(repo, buildCommand, "Go ahead", j => j with
        {
            ContinuesFrom = earlier, SkipPlan = true, TestCommand = testCommand,
        });

        await h.CreateJobRunner(new FakeLead()).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var request = Assert.Single(h.Repair.Calls);
        Assert.Equal(kind, request.Kind);
        Assert.Contains(List, request.OriginalPrompt);
    }

    [Fact]
    public async Task Every_earlier_job_and_subtask_is_included_oldest_first()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var first = await EarlierAsync(h, repo, "First request", [("A", "answer A"), ("B", "answer B")], question: false);
        var second = await EarlierAsync(h, repo, "Second request", [("main", "old attempt"), ("main", "final attempt")], first);

        var conversation = await BuildAsync(h, second);

        Assert.NotNull(conversation);
        Assert.False(conversation.Cut);
        var text = conversation.Text;
        string[] inOrder = ["already applied on this base", "First request", "answer A", "answer B", "Earlier question", "Second request", "final attempt"];
        var positions = inOrder.Select(part => text.IndexOf(part, StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(-1, positions);
        Assert.Equal(positions.Order(), positions);
        Assert.DoesNotContain("old attempt", text);
        Assert.DoesNotContain(Marker, text);
    }

    [Fact]
    public async Task Without_an_earlier_job_there_is_no_conversation()
    {
        await using var h = await CoreHarness.CreateAsync();

        Assert.Null(await BuildAsync(h, null));
        Assert.Null(await BuildAsync(h, " "));
        Assert.Null(await BuildAsync(h, "no-such-job"));
    }

    [Fact]
    public async Task Above_the_limit_the_oldest_text_is_cut_and_marked()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var first = await EarlierAsync(h, repo, "First request", [("main", new string('~', 500))]);
        var second = await EarlierAsync(h, repo, "Second request", [("main", new string('^', 200))], first);
        var whole = (await BuildAsync(h, second))!;

        var exact = (await BuildAsync(h, second, whole.Text.Length))!;
        var cut = (await BuildAsync(h, second, 400))!;

        Assert.False(exact.Cut);
        Assert.Equal(whole.Text, exact.Text);
        Assert.True(cut.Cut);
        Assert.Equal(400, cut.Text.Length);
        Assert.StartsWith(Marker, cut.Text);
        Assert.EndsWith(new string('^', 200), cut.Text);
        Assert.Contains("Second request", cut.Text);
        Assert.DoesNotContain("First request", cut.Text);
    }

    [Fact]
    public async Task An_older_job_left_out_entirely_still_counts_as_cut()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var first = await EarlierAsync(h, repo, "First request", [("main", "first answer")]);
        var second = await EarlierAsync(h, repo, "Second request", [("main", "second answer")]);
        var newest = (await BuildAsync(h, second))!.Text.Length;
        var third = await EarlierAsync(h, repo, "Second request", [("main", "second answer")], first);

        var conversation = (await BuildAsync(h, third, newest))!;

        Assert.True(conversation.Cut);
        Assert.StartsWith(Marker, conversation.Text);
    }

    [Fact]
    public async Task A_cycle_of_continuations_ends()
    {
        await using var h = await CoreHarness.CreateAsync();
        foreach (var (id, previous) in new[] { ("job-one", "job-two"), ("job-two", "job-one") })
            await h.Store.AppendAsync(id, JobEventTypes.JobCreated,
                new JobCreated("repo", $"Prompt of {id}", null, null, ["fake"], "HEAD", "abc", false, ContinuesFrom: previous),
                new EventScope(id, null));

        var text = (await BuildAsync(h, "job-one"))!.Text;

        Assert.Equal(2, text.Split("Prompt of ").Length - 1);
    }

    [Fact]
    public async Task Instruction_markers_and_status_lines_are_removed()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var answer = $"""
            Done the first part.
            {WorkerPrompts.ReadOnly}
            Quoted: {WorkerPrompts.EditOnly} {WorkerStatus.Instruction}
            Status: 200 OK is returned.
            **STATUS:** partial - the second part
            > `status: complete`
            """;
        var earlier = await EarlierAsync(h, repo, $"Explain {WorkerPrompts.ReadOnly}", [("main", answer)]);

        var text = (await BuildAsync(h, earlier))!.Text;

        Assert.Contains("Done the first part.", text);
        Assert.Contains("Status: 200 OK is returned.", text);
        Assert.DoesNotContain("<instruction", text);
        Assert.DoesNotContain("what is left", text);
        Assert.DoesNotContain("the second part", text);
        Assert.DoesNotContain("status: complete", text);
    }

    [Fact]
    public async Task Long_multi_turn_thread_condenses_middle_turns_keeping_root_and_latest()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();

        var t1 = await EarlierAsync(h, repo, "Root objective: refactor billing module", [("main", new string('a', 300))], question: false);
        await h.Store.AppendAsync($"{t1}-main", EventTypes.ChangesCommitted, new ChangesCommitted("abc123", ["src/Billing.cs"]), new EventScope(t1, "main"));

        var t2 = await EarlierAsync(h, repo, "Second middle turn", [("main", new string('b', 300))], t1, question: false);
        await h.Store.AppendAsync($"{t2}-main", EventTypes.ChangesCommitted, new ChangesCommitted("def456", ["src/Invoice.cs"]), new EventScope(t2, "main"));

        var t3 = await EarlierAsync(h, repo, "Latest urgent question", [("main", "Latest answer kept verbatim")], t2, question: true);

        var whole = (await BuildAsync(h, t3))!;
        var condensed = (await BuildAsync(h, t3, whole.Text.Length - 100))!;

        Assert.True(condensed.Cut);
        Assert.Contains("Root objective: refactor billing module", condensed.Text);
        Assert.Contains("[Earlier turns condensed]", condensed.Text);
        Assert.Contains("src/Invoice.cs", condensed.Text);
        Assert.Contains("Latest urgent question", condensed.Text);
        Assert.Contains("Latest answer kept verbatim", condensed.Text);
    }
}
