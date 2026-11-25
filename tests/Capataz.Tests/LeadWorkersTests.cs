using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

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

    [Theory]
    [InlineData(true, "fake")]
    [InlineData(false, "fake,fake-noop")]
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
        var lead = new FakeLead().Enqueue(new Plan([new Subtask("a", "A", "Do a", ["a.txt"], [], "done", "fake")]));
        var runner = h.CreateJobRunner(lead, signals: new Signals(new QuotaSignal("fake-noop", 80, "30 dias", null)));

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var request = Assert.Single(lead.Requests);
        Assert.Equal(expected, string.Join(',', request.AllowedWorkers));
        // The lead reads a checkout of the base commit, removed afterwards.
        Assert.NotEqual(repo.Path, request.RepoPath);
        Assert.False(Directory.Exists(request.RepoPath));
        Assert.Contains(await h.JobStreamEventsAsync(jobId), e => e.Type == JobEventTypes.JobCompleted);
    }
}
