using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class LeadWorkersTests
{
    private sealed class Signals(params QuotaSignal[] quotas) : IRouteSignals
    {
        public Task<RouteSignals> GetAsync(string repoPath, CancellationToken ct) => Task.FromResult(new RouteSignals(quotas, []));
    }

    [Fact]
    public void The_lead_prompt_carries_the_signals()
    {
        var prompt = LeadPrompt.Build(new LeadRequest("r", "do it", ["dsh"], null, null, Signals: "- codex: 79% used"));

        Assert.Contains("- codex: 79% used", prompt);
    }

    [Fact]
    public void Only_a_dsh_only_plan_asks_for_small_steps()
    {
        string Prompt(params string[] workers) => LeadPrompt.Build(new LeadRequest("r", "do it", workers, null, null));

        Assert.Contains("SMALL steps", Prompt("dsh"));
        Assert.Contains("exactly ONE subtask", Prompt("dsh"));
        Assert.DoesNotContain("SMALLEST number", Prompt("dsh"));
        Assert.Contains("SMALLEST number", Prompt("dsh", "codex"));
    }

    [Fact]
    public async Task A_subtask_that_cites_an_issue_gets_its_text_even_when_the_request_cites_none()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Resolve the issues of the repo");
        var lead = new FakeLead().Enqueue(new Plan([new Subtask("a", "#7: observer", "Do a", ["a.txt"], [], "done", "fake")]));
        // A missing `gh` still yields the block, saying the issue could not be read.
        var runner = h.CreateJobRunner(lead, issueReader: new IssueReader("capataz-no-such-gh"));

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var created = Assert.Single(await h.SubtaskEventsAsync(jobId, "a"), e => e.Type == EventTypes.TaskCreated);
        var prompt = created.GetPayload<TaskCreated>().Prompt;
        Assert.Contains("## Cited GitHub issues", prompt);
        Assert.Contains("### #7", prompt);
        Assert.Contains("## Before you finish", prompt);
    }

    [Theory]
    [InlineData(true, "fake")]
    [InlineData(false, "fake,fake-noop")]
    [Trait("Category", "Slow")]
    public async Task A_worker_near_its_quota_is_left_out_only_when_capataz_chose_the_workers(bool auto, string expected)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with
        {
            AllowedWorkers = ["fake", "fake-noop"],
            PlanOnly = true,
            Decision = new RouteDecision(false, "fake", null, null, true, "r", "haiku", AutoWorkers: auto),
        });
        var lead = new FakeLead().Enqueue(new Plan([new Subtask("a", "Add a", "Do a", ["a.txt"], [], "done", "fake")]));
        var runner = h.CreateJobRunner(lead, signals: new Signals(new QuotaSignal("fake-noop", 80, "30 dias", null)));

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var request = Assert.Single(lead.Requests);
        Assert.Equal(expected, string.Join(',', request.AllowedWorkers));
        // The lead reads a checkout of the base commit, removed afterwards.
        Assert.NotEqual(repo.Path, request.RepoPath);
        Assert.False(Directory.Exists(request.RepoPath));
        Assert.Contains(await h.JobStreamEventsAsync(jobId), e => e.Type == JobEventTypes.JobCompleted);
    }

    [Fact]
    public async Task Auto_workers_keep_only_free_workers_when_available()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Workers["fake"] = new WorkerEntryOptions { Billing = "Free" };
        h.Options.Workers["fake-noop"] = new WorkerEntryOptions { Billing = "Subscription" };
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with
        {
            AllowedWorkers = ["fake", "fake-noop"],
            PlanOnly = true,
            Decision = new RouteDecision(false, "fake", null, null, true, "r", "rule", AutoWorkers: true),
        });
        var lead = new FakeLead().Enqueue(new Plan([new Subtask("a", "Add a", "Do a", ["a.txt"], [], "done", "fake")]));
        var runner = h.CreateJobRunner(lead);

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var request = Assert.Single(lead.Requests);
        Assert.Equal(["fake"], request.AllowedWorkers);
    }

    [Fact]
    public async Task AcpLead_plans_in_read_only_mode_using_acp_worker()
    {
        var seenPrompt = "";
        var worker = new StubWorker("agy-gemini", prompt =>
        {
            seenPrompt = prompt;
            return """
                {
                  "summary": "Plan summary",
                  "atomic": false,
                  "subtasks": [
                    {
                      "id": "impl",
                      "title": "Implement",
                      "description": "Edit a.txt",
                      "files": ["a.txt"],
                      "dependsOn": [],
                      "acceptance": "a.txt updated",
                      "worker": "opencode",
                      "verifyAlone": true,
                      "decisions": []
                    }
                  ]
                }
                """;
        });
        var acpLead = new AcpLead("agy-gemini", worker, Options.Create(new CapatazOptions()));
        var result = await acpLead.PlanAsync(
            new LeadRequest(".", "Implement feature", ["opencode"], null, null),
            CancellationToken.None);

        Assert.NotNull(result.Plan);
        Assert.Equal("agy-gemini", result.Usage.Provider);
        Assert.True(WorkerPrompts.IsReadOnly(seenPrompt));
        Assert.Equal("opencode", Assert.Single(result.Plan!.Subtasks).Worker);
    }

    private sealed class StubWorker(string name, Func<string, string> answer) : IWorker
    {
        public string Name => name;

        public Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit,
            Func<OutputLine, ValueTask> onProgress, CancellationToken cancellationToken, WorkerSettings? settings = null) =>
            Task.FromResult(new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), answer(prompt), false, false, TimeSpan.FromMilliseconds(20)));
    }
}
