using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Memory;
using Capataz.Core.Stats;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>What the job runner does with the repository memory and with the lead's live output.</summary>
public sealed class JobRunnerMemoryTests
{
    private static readonly RepoMemoryItem Item = new(
        "repo", "negative", "mexer em Generated.cs", [], "job-1", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(30));

    private sealed class StubStore(Func<IReadOnlyList<RepoMemoryItem>> relevant) : IRepoMemoryStore
    {
        public List<(string RepoKey, string Prompt, int Max)> Calls { get; } = [];

        public Task AddAsync(RepoMemoryItem item, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<RepoMemoryItem>> RelevantAsync(
            string repoKey, string prompt, IReadOnlyList<string> files, int max, DateTimeOffset now, CancellationToken ct)
        {
            lock (Calls)
                Calls.Add((repoKey, prompt, max));
            return Task.FromResult(relevant());
        }
    }

    /// <summary>Answers with one subtask, after sending <paramref name="lines"/> through <see cref="LeadRequest.OnLine"/>.</summary>
    private sealed class LineLead(params string[] lines) : ILead
    {
        public string Name => "line-lead";

        public List<LeadRequest> Requests { get; } = [];

        public async Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            if (request.OnLine is { } onLine)
                foreach (var line in lines)
                    await onLine(line);
            var plan = new Plan([new Subtask("main", "Title", "Do it", [], [], "done", "fake")]);
            return new LeadResult(plan, null, new LeadUsage(null, null, 0, null, false));
        }
    }

    private static JobRunner Runner(
        CoreHarness h, ILead lead, TaskEventHub? hub, IRepoMemoryStore? memory, Verifier? verifier = null)
    {
        var options = Options.Create(h.Options);
        return Build.JobRunner(
            lead, h.Scheduler, h.Store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(h.Worktrees, h.Paths, h.Store),
            new JobVerifier(verifier ?? new Verifier(h.Worktrees), h.Worktrees, h.Store, options, h.Paths),
            h.Repair, h.Worktrees, h.Paths, hub: hub, memory: memory);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_lead_gets_the_memory_only_when_it_is_on(bool enabled)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Memory.Enabled = enabled;
        h.Options.Memory.MaxItems = 3;
        var store = new StubStore(() => [Item]);
        var lead = new LineLead();
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { PlanOnly = true });

        await Runner(h, lead, null, store).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var request = Assert.Single(lead.Requests);
        if (enabled)
        {
            Assert.Equal("- evite: mexer em Generated.cs", request.Memory);
            var call = Assert.Single(store.Calls);
            Assert.Equal(ArmStatistics.RepoKey(repo.Path), call.RepoKey);
            Assert.Contains("Build the thing", call.Prompt);
            Assert.Equal(3, call.Max);
        }
        else
        {
            Assert.Null(request.Memory);
            Assert.Empty(store.Calls);
        }
    }

    [Fact]
    public async Task A_memory_store_that_fails_does_not_fail_the_job()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Memory.Enabled = true;
        var lead = new LineLead();
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { PlanOnly = true });

        await Runner(h, lead, null, new StubStore(() => throw new InvalidOperationException("boom")))
            .RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        Assert.Null(Assert.Single(lead.Requests).Memory);
        Assert.Equal(JobStatus.Planned, JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow).Status);
    }

    [Fact]
    public async Task The_memory_reaches_the_prompt_of_the_subtask()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Memory.Enabled = true;
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with
        {
            AllowedWorkers = ["fake-noop"], Question = true, SkipPlan = true,
        });

        await Runner(h, new LineLead(), null, new StubStore(() => [Item]))
            .RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var created = Assert.Single(await h.SubtaskEventsAsync(jobId, "main"), e => e.Type == EventTypes.TaskCreated);
        var prompt = created.GetPayload<TaskCreated>().Prompt;
        Assert.Contains("## Repository memory", prompt);
        Assert.Contains("- evite: mexer em Generated.cs", prompt);
    }

    [Fact]
    public async Task The_lead_output_is_published_as_worker_output_and_activity()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { PlanOnly = true });
        var lead = new LineLead("thinking...", """{"type":"tool_call","tool":"read","input":{"file_path":"src/A.cs"}}""");
        using var subscription = h.Hub.SubscribeJob(jobId);

        await Runner(h, lead, h.Hub, null).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var seen = new List<StreamEvent>();
        while (subscription.Reader.TryRead(out var e))
            seen.Add(e);
        var output = seen.Where(e => e.Type == EventTypes.WorkerOutput).ToList();
        Assert.Equal(2, output.Count);
        Assert.All(output, e =>
        {
            Assert.False(e.Durable);
            Assert.Equal("lead", e.SubtaskId);
            Assert.Equal(jobId, e.JobId);
        });
        Assert.Equal("thinking...", output[0].Data.GetProperty("line").GetString());
        Assert.Equal("stdout", output[0].Data.GetProperty("stream").GetString());
        var activity = Assert.Single(seen, e => e.Type == EventTypes.WorkerActivity);
        Assert.Equal("lead", activity.SubtaskId);
        Assert.Equal("read", activity.Data.GetProperty("tool").GetString());
        Assert.Equal("src/A.cs", activity.Data.GetProperty("target").GetString());
    }

    [Fact]
    public async Task Without_a_hub_the_lead_gets_no_line_callback()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var lead = new LineLead("ignored");
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { PlanOnly = true });

        await Runner(h, lead, null, null).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        Assert.Null(Assert.Single(lead.Requests).OnLine);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_verification_slot_is_prewarmed_during_the_plan_only_when_it_is_on(bool prewarm)
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var pool = new TempDir("capataz-prewarm");
        await using var h = await CoreHarness.CreateAsync();
        h.Options.WarmPool = true;
        h.Options.PrewarmOnPlan = prewarm;
        var verifier = new Verifier(h.Worktrees) { WarmPool = true, MaxConcurrentRuns = 2, PoolRoot = pool.Path };
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { PlanOnly = true });

        await Runner(h, new LineLead(), null, null, verifier).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        bool Prepared() => Directory.Exists(pool.Path)
            && Directory.EnumerateDirectories(pool.Path).SelectMany(Directory.EnumerateDirectories).Any(Directory.Exists);
        if (prewarm)
            Assert.True(await h.WaitUntilAsync(() => Task.FromResult(Prepared())));
        else
            Assert.False(Prepared());
    }
}
