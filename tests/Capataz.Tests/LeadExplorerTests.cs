using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>The read-only explorer before the lead (Lead:Explorer) and its trial (Lead:ExplorerTrialRate).</summary>
public sealed class LeadExplorerTests
{
    private const string GoodAnswer =
        "{\"files\":[\"src/A.cs\",\"src\\\\B.cs\"],\"entryPoints\":[\"A.Run in src/A.cs\"],\"testCommands\":[\"dotnet test --filter A\"],\"risks\":[\"B.cs has a twin overload\"],\"notes\":\"Follow the style of A.\"}";

    private sealed class FixedRandom(double value) : Random
    {
        public override double NextDouble() => value;
    }

    private static LeadOptions Explorer(string? worker, double rate) => new() { Explorer = worker, ExplorerTrialRate = rate };

    [Theory]
    [InlineData(null, 1.0, true)]
    [InlineData("  ", 1.0, true)]
    [InlineData("codex", 0.0, true)]
    [InlineData("codex", 1.0, false)]
    public void Without_an_explorer_a_zero_rate_or_a_job_without_plan_nothing_is_drawn(string? worker, double rate, bool planned) =>
        Assert.Null(ExplorerTrial.Draw(Explorer(worker, rate), planned, new FixedRandom(0)));

    [Fact]
    public void A_full_rate_always_explores_with_propensity_one() =>
        Assert.Equal(new ExplorerTrial(ExplorerTrial.Explorer, 1, "codex"),
            ExplorerTrial.Draw(Explorer(" codex ", 1), true, new FixedRandom(0.99)));

    [Theory]
    [InlineData(0.29, ExplorerTrial.Explorer, 0.3)]
    [InlineData(0.30, ExplorerTrial.None, 0.7)]
    public void A_partial_rate_draws_the_arm_and_records_its_propensity(double draw, string arm, double propensity)
    {
        var trial = ExplorerTrial.Draw(Explorer("codex", 0.3), true, new FixedRandom(draw))!;

        Assert.Equal(arm, trial.Arm);
        Assert.Equal(propensity, trial.Propensity, 9);
        Assert.Equal("codex", trial.Worker);
    }

    [Fact]
    public void The_handoff_is_parsed_and_rendered_with_every_part()
    {
        var handoff = ExplorerHandoffFormat.Parse("Found it:\n" + GoodAnswer)!;

        Assert.Equal(["src/A.cs", "src/B.cs"], handoff.Files);
        Assert.Equal(["A.Run in src/A.cs"], handoff.EntryPoints);
        Assert.Equal(["dotnet test --filter A"], handoff.TestCommands);
        Assert.Equal(["B.cs has a twin overload"], handoff.Risks);

        var text = ExplorerHandoffFormat.Render(handoff, 4000);
        Assert.StartsWith(ExplorerHandoffFormat.Header, text);
        foreach (var part in new[] { "- src/B.cs", "Entry points:", "- dotnet test --filter A", "Risks:", "Follow the style of A." })
            Assert.Contains(part, text);
        Assert.EndsWith("[truncated]", ExplorerHandoffFormat.Render(handoff, 120));
        Assert.Equal(120, ExplorerHandoffFormat.Render(handoff, 120).Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no json")]
    [InlineData("{\"files\":[],\"notes\":\"\"}")]
    public void An_answer_without_content_gives_no_handoff(string output) =>
        Assert.Null(ExplorerHandoffFormat.Parse(output));

    [Fact]
    public void The_handoff_goes_after_the_stable_prefix_and_before_the_job()
    {
        var request = new LeadRequest("r", "THE JOB", ["dsh"], null, null, RepoMap: "src/A.cs");
        var plain = LeadPrompt.Build(request);
        var explored = LeadPrompt.Build(request with { Explorer = "## Explorer handoff\nfiles" });

        var prefix = plain[..plain.IndexOf(LeadPrompt.DynamicSectionHeader, StringComparison.Ordinal)];
        Assert.StartsWith(prefix, explored);
        Assert.DoesNotContain("Explorer handoff", plain);
        var header = explored.IndexOf(LeadPrompt.DynamicSectionHeader, StringComparison.Ordinal);
        var handoff = explored.IndexOf("## Explorer handoff", StringComparison.Ordinal);
        Assert.True(header < handoff && handoff < explored.IndexOf("THE JOB", StringComparison.Ordinal));
    }

    [Fact]
    public void The_explorer_prompt_is_read_only_and_asks_for_the_handoff()
    {
        var job = new JobCreated("r", "Add the endpoint", null, null, ["dsh"], "main", "abc", false, Issues: "#35 the issue");

        var prompt = Scout.BuildExplorerPrompt(job, "map");

        Assert.True(Capataz.Core.Workers.WorkerPrompts.IsReadOnly(prompt));
        foreach (var part in new[] { "entryPoints", "testCommands", "risks", "Add the endpoint", "#35 the issue", "map" })
            Assert.Contains(part, prompt);
    }

    private sealed class FakeExplorer(ExplorerHandoff? handoff) : ILeadExplorer
    {
        public List<(string Directory, string Worker)> Calls { get; } = [];

        public System.Collections.Concurrent.ConcurrentQueue<ExplorerFocus?> Focuses { get; } = [];

        public Task<ExplorerHandoff?> ExploreAsync(
            string jobId, JobCreated job, string directory, string worker, string? repoMap, CancellationToken ct, ExplorerFocus? focus = null)
        {
            Focuses.Enqueue(focus);
            lock (Calls)
                Calls.Add((directory, worker));
            return Task.FromResult(handoff);
        }
    }

    /// <summary>Plans only exploration the first <paramref name="times"/> times.</summary>
    private sealed class ExploringLead(int times) : ILead
    {
        public string Name => "exploring-lead";

        public List<LeadRequest> Requests { get; } = [];

        public Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            var plan = Requests.Count <= times
                ? new Plan([new Subtask("explore-auth", "Explore the login", "Find who checks the token", [], [], "understood", "fake"),
                    new Subtask("explore-ui", "Explore the screen", "Find the form", [], [], "understood", "fake")])
                : new Plan([new Subtask("main", "Title", "Do it", [], [], "done", "fake")]);
            return Task.FromResult(new LeadResult(plan, null, new LeadUsage(null, null, 0, null, false)));
        }
    }

    [Theory]
    [InlineData(1, JobStatus.Planned)]
    [InlineData(5, JobStatus.Failed)]
    public async Task A_plan_that_only_explores_is_explored_once_and_asked_for_again(int times, JobStatus status)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Lead.ReusePlans = false;
        var explorer = new FakeExplorer(new ExplorerHandoff([], ["Login.Check"], [], [], ""));
        var lead = new ExploringLead(times);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with
        {
            PlanOnly = true, ExplorerTrial = new ExplorerTrial(ExplorerTrial.Explorer, 1, "codex"),
        });

        await Runner(h, lead, explorer).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        // The one of the trial, then one per subtask of the first plan; the second plan of that kind is refused.
        Assert.Equal([null, "Explore the login: Find who checks the token", "Explore the screen: Find the form"], explorer.Focuses.Select(f => f?.Text));
        Assert.Contains("Login.Check", lead.Requests[1].Explorer);
        var events = await h.Store.ReadJobAsync(jobId);
        Assert.Single(events, e => e.Type == JobEventTypes.PlanReplan);
        Assert.Equal(status, JobProjection.Fold(events, DateTimeOffset.UtcNow).Status);
    }

    [Fact]
    public async Task Exploration_only_plan_falls_back_to_lexical_prefetch_when_the_explorer_fails()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "LoginForm.cs"), "class LoginForm { bool checksToken; }");
        await repo.Git.RunAsync(repo.Path, ["add", "-A"]);
        await repo.Git.RunAsync(repo.Path, ["commit", "-m", "form"]);
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Lead.ReusePlans = false;
        var lead = new ExploringLead(1);
        var head = (await repo.Git.RunAsync(repo.Path, ["rev-parse", "HEAD"])).StdOut.Trim();
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { PlanOnly = true, BaseCommit = head });

        await Runner(h, lead, new FakeExplorer(null)).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        Assert.Contains("- LoginForm.cs", lead.Requests[1].Explorer);
        Assert.Contains("checksToken", lead.Requests[1].Explorer);
        Assert.Equal(JobStatus.Planned, JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow).Status);
    }

    [Fact]
    public void Several_handoffs_become_one_with_known_files_and_the_most_named_first()
    {
        static ExplorerHandoff H(string[] files, string[] tests) => new(files, [], tests, [], "");

        var merged = HandoffMerger.Merge(
            [H(["src/A.cs", "src/B.cs:12"], ["dotnet test"]), H(["src/Invented.cs", "src/B.cs"], ["dotnet test"]), H(["./src/C.cs"], [])],
            path => path != "src/Invented.cs")!;

        Assert.Equal(["src/B.cs", "src/A.cs", "src/C.cs"], merged.Files);
        Assert.Equal(["dotnet test"], merged.TestCommands);
        Assert.Null(HandoffMerger.Merge([H(["src/Invented.cs"], [])], _ => false));
    }

    private sealed class RecordingLead : ILead
    {
        public string Name => "recording-lead";

        public List<LeadRequest> Requests { get; } = [];

        public Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            var plan = new Plan([new Subtask("main", "Title", "Do it", [], [], "done", "fake")]);
            return Task.FromResult(new LeadResult(plan, null, new LeadUsage(null, null, 0, null, false)));
        }
    }

    private static JobRunner Runner(CoreHarness h, ILead lead, ILeadExplorer explorer)
    {
        var options = Options.Create(h.Options);
        return Build.JobRunner(
            lead, h.Scheduler, h.Store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(h.Worktrees, h.Paths, h.Store),
            new JobVerifier(new Verifier(h.Worktrees), h.Worktrees, h.Store, options, h.Paths),
            h.Repair, h.Worktrees, h.Paths, explorer: explorer);
    }

    [Theory]
    [InlineData(ExplorerTrial.Explorer, true)]
    [InlineData(ExplorerTrial.None, false)]
    public async Task Only_the_explorer_arm_explores_before_the_lead_and_hands_it_the_result(string arm, bool explores)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Lead.ReusePlans = false;
        var explorer = new FakeExplorer(ExplorerHandoffFormat.Parse(GoodAnswer));
        var lead = new RecordingLead();
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with
        {
            PlanOnly = true, ExplorerTrial = new ExplorerTrial(arm, 0.5, "codex"),
        });

        await Runner(h, lead, explorer).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var request = Assert.Single(lead.Requests);
        if (explores)
        {
            var call = Assert.Single(explorer.Calls);
            Assert.Equal("codex", call.Worker);
            // The explorer reads the same checkout the lead plans in.
            Assert.Equal(request.RepoPath, call.Directory);
            Assert.StartsWith(ExplorerHandoffFormat.Header, request.Explorer);
            Assert.Contains("dotnet test --filter A", request.Explorer);
        }
        else
        {
            Assert.Empty(explorer.Calls);
            Assert.Null(request.Explorer);
        }
    }

    [Fact]
    public async Task An_explorer_without_a_handoff_leaves_the_lead_prompt_as_it_was()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var lead = new RecordingLead();
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with
        {
            PlanOnly = true, ExplorerTrial = new ExplorerTrial(ExplorerTrial.Explorer, 1, "codex"),
        });

        await Runner(h, lead, new FakeExplorer(null)).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        Assert.Null(Assert.Single(lead.Requests).Explorer);
        Assert.Equal(JobStatus.Planned, JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow).Status);
    }

    private static readonly DateTimeOffset At = UsageEnv.Utc(2026, 11, 10);

    private static async Task ExplorerJobAsync(UsageEnv env, string jobId, string arm, LeadUsage[]? attempts, bool planned,
        bool? completed, decimal explorerCost = 0)
    {
        env.Time.Now = At;
        await env.Store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated("repo", "prompt", null, null, ["dsh"], "main", "abc", false,
                ExplorerTrial: new ExplorerTrial(arm, 0.5, "codex")),
            new EventScope(jobId, null));
        if (explorerCost > 0)
            await env.Store.AppendAsync(jobId, JobEventTypes.ScoutFinished,
                new ScoutFinished(Scout.ExplorerSubtaskId, "codex", true, 3, explorerCost, 1000, null), new EventScope(jobId, null));
        var plan = new Plan([new Subtask("main", "T", "D", [], [], "done", "dsh")]);
        if (planned)
            await env.Store.AppendAsync(jobId, JobEventTypes.PlanCreated,
                new PlanCreated(1, plan, [], attempts ?? [], ReusedFrom: attempts is null ? "earlier" : null), new EventScope(jobId, null));
        else
            await env.Store.AppendAsync(jobId, JobEventTypes.PlanRejected, new PlanRejected("bad", attempts!), new EventScope(jobId, null));
        if (completed == true)
            await env.JobCompletedAsync(jobId, false, At.AddSeconds(30));
        else if (completed == false)
            await env.JobFailedAsync(jobId, At.AddSeconds(30));
    }

    private static LeadUsage Usage(decimal cost, int turns, long input) =>
        new(new TokenUsage(input, 0, 0, 100, 0), cost, 1000, "sonnet", true, turns);

    [Fact]
    public async Task The_explorer_trial_compares_lead_cost_turns_and_approval_per_arm()
    {
        using var env = await UsageEnv.CreateAsync(At);
        await ExplorerJobAsync(env, "e1", ExplorerTrial.Explorer, [Usage(0.1m, 4, 1000)], true, true, explorerCost: 0.02m);
        await ExplorerJobAsync(env, "e2", ExplorerTrial.Explorer, [Usage(0.1m, 5, 2000), Usage(0.2m, 5, 3000)], false, false);
        await ExplorerJobAsync(env, "n1", ExplorerTrial.None, [Usage(0.2m, 8, 4000)], true, true);
        // A reused plan ran no lead, and a running job has not ended: neither counts.
        await ExplorerJobAsync(env, "n2", ExplorerTrial.None, null, true, true);
        await ExplorerJobAsync(env, "n3", ExplorerTrial.None, [Usage(0.2m, 8, 4000)], true, null);

        var arms = (await Build.AdvisorReportService(env.Store, Options.Create(new CapatazOptions()))
            .GetAsync(UsageEnv.Utc(2026, 11, 1, 0), UsageEnv.Utc(2026, 12, 1, 0), CancellationToken.None)).ExplorerTrial!;

        Assert.Equal([ExplorerTrial.Explorer, ExplorerTrial.None], arms.Select(a => a.Arm));
        var explorer = arms[0];
        Assert.Equal((2, 0.5), (explorer.N, explorer.ApprovedRate));
        Assert.Equal(0.2, explorer.MeanLeadCostUsd, 6);
        Assert.Equal(7, explorer.MeanLeadTurns, 6);
        Assert.Equal(3000, explorer.MeanLeadInputTokens, 6);
        Assert.Equal(0.01, explorer.MeanExplorerCostUsd, 6);
        Assert.Equal(0.5, explorer.MeanPropensity, 6);
        var none = arms[1];
        Assert.Equal((1, 1.0), (none.N, none.ApprovedRate));
        Assert.Equal(0.2, none.MeanLeadCostUsd, 6);
        Assert.Equal(0, none.MeanExplorerCostUsd, 6);
    }
}
