using Capataz.Core;
using Capataz.Core.Contracts;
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
    private const string Lesson = "evite: mexer em Generated.cs quebra o build";

    // Without a cited file the search needs two distinct terms or an identifier: "build" and "Generated.cs".
    private const string Prompt = "Fix the build without touching Generated.cs";

    /// <summary>A search that fails, as a broken database would.</summary>
    private sealed class FailingSearch : IMemorySearch
    {
        public Task<IReadOnlyList<RetrievalResult>> SearchAsync(MemorySearchRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("boom");
    }

    /// <summary>Answers with one subtask, after sending <paramref name="lines"/> through <see cref="LeadRequest.OnLine"/>.</summary>
    private sealed class LineLead(params string[] lines) : ILead
    {
        public string Name => "line-lead";

        public string Worker { get; init; } = "fake";

        public List<LeadRequest> Requests { get; } = [];

        public async Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            if (request.OnLine is { } onLine)
                foreach (var line in lines)
                    await onLine(line);
            var plan = new Plan([new Subtask("main", "Title", "Do it", [], [], "done", Worker)]);
            return new LeadResult(plan, null, new LeadUsage(null, null, 0, null, false));
        }
    }

    private static JobRunner Runner(
        CoreHarness h, ILead lead, TaskEventHub? hub, IRepoMemoryStore? memory, Verifier? verifier = null,
        IMemorySearch? search = null)
    {
        var options = Options.Create(h.Options);
        return Build.JobRunner(
            lead, h.Scheduler, h.Store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(h.Worktrees, h.Paths, h.Store),
            new JobVerifier(verifier ?? new Verifier(h.Worktrees), h.Worktrees, h.Store, options, h.Paths),
            h.Repair, h.Worktrees, h.Paths, hub: hub, memory: memory,
            memorySearch: search ?? (memory is null ? null : new SqliteMemorySearch(h.Db)));
    }

    /// <summary>The real store of the harness, with one lesson about the repository that matches <see cref="Prompt"/>.</summary>
    private static async Task<IRepoMemoryStore> MemoryAsync(CoreHarness h, TempGitRepo repo)
    {
        var memory = new SqliteRepoMemoryStore(h.Db);
        await memory.AddAsync(new RepoMemoryItem(
            ArmStatistics.RepoKey(repo.Path), "negative", "mexer em Generated.cs quebra o build", [], "job-1",
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            CancellationToken.None);
        return memory;
    }

    private static async Task<List<MemoryInjected>> InjectedAsync(CoreHarness h, string jobId) =>
        (await h.Store.ReadJobAsync(jobId))
            .Where(e => e.Type == JobEventTypes.MemoryInjected)
            .Select(e => e.GetPayload<MemoryInjected>())
            .ToList();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_lead_gets_the_memory_only_when_it_is_on(bool enabled)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Memory.Enabled = enabled;
        var lead = new LineLead();
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: Prompt, configure: j => j with { PlanOnly = true });

        await Runner(h, lead, null, await MemoryAsync(h, repo)).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var request = Assert.Single(lead.Requests);
        if (enabled)
        {
            Assert.Contains(Lesson, request.Memory);
            Assert.Single(await InjectedAsync(h, jobId));
        }
        else
        {
            Assert.Null(request.Memory);
            Assert.Empty(await InjectedAsync(h, jobId));
        }
    }

    [Fact]
    public async Task A_memory_search_that_fails_does_not_fail_the_job()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Memory.Enabled = true;
        var lead = new LineLead();
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: Prompt, configure: j => j with { PlanOnly = true });

        await Runner(h, lead, null, await MemoryAsync(h, repo), search: new FailingSearch())
            .RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        Assert.Null(Assert.Single(lead.Requests).Memory);
        Assert.Equal(JobStatus.Planned, JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow).Status);
    }

    [Fact]
    public async Task The_memory_reaches_the_lead_and_the_subtask_and_is_recorded_once()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Memory.Enabled = true;
        var lead = new LineLead { Worker = "fake-noop" };
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: Prompt, configure: j => j with
        {
            AllowedWorkers = ["fake-noop"], Question = true,
        });

        await Runner(h, lead, null, await MemoryAsync(h, repo))
            .RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        Assert.Contains(Lesson, Assert.Single(lead.Requests).Memory);
        var created = Assert.Single(await h.SubtaskEventsAsync(jobId, "main"), e => e.Type == EventTypes.TaskCreated);
        var prompt = created.GetPayload<TaskCreated>().Prompt;
        Assert.Contains("## Repository memory", prompt);
        Assert.Contains(Lesson, prompt);
        var injected = Assert.Single(await InjectedAsync(h, jobId));
        Assert.Equal("prompt", injected.Target);
        Assert.Single(injected.Items);
    }

    [Fact]
    public async Task The_lead_output_is_published_as_worker_output_and_activity()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: Prompt, configure: j => j with { PlanOnly = true });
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
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: Prompt, configure: j => j with { PlanOnly = true });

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
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: Prompt, configure: j => j with { PlanOnly = true });

        await Runner(h, new LineLead(), null, null, verifier).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        bool Prepared() => Directory.Exists(pool.Path)
            && Directory.EnumerateDirectories(pool.Path).SelectMany(Directory.EnumerateDirectories).Any(Directory.Exists);
        if (prewarm)
            Assert.True(await h.WaitUntilAsync(() => Task.FromResult(Prepared())));
        else
            Assert.False(Prepared());
    }

    [Fact]
    public async Task The_lead_and_the_worker_are_told_about_the_other_sessions()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var lead = new LineLead();
        var (alone, first) = await h.CreateJobAsync(repo, prompt: "Trocar o frete");
        await Runner(h, lead, null, null).RunAsync(alone, first, CancellationToken.None, CancellationToken.None);
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Exportar CSV");

        await Runner(h, lead, null, null).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        Assert.Null(lead.Requests[0].Sessions);
        Assert.Contains("Trocar o frete", lead.Requests[1].Sessions);
        Assert.Contains(lead.Requests[1].Sessions!, LeadPrompt.Build(lead.Requests[1]));
        async Task<string> WorkerPromptAsync(string id) => (await h.Store.ReadJobAsync(id))
            .First(e => e.Type == EventTypes.TaskCreated).GetPayload<TaskCreated>().Prompt;
        Assert.DoesNotContain("## Other sessions", await WorkerPromptAsync(alone));
        Assert.Contains(lead.Requests[1].Sessions!, await WorkerPromptAsync(jobId));
    }
}
