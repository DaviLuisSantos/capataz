using Capataz.Core;
using Capataz.Core.Api;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>The repair engine's test guard: a skipped test fails the attempt, an edited existing test is verified as in the base.</summary>
public sealed class RepairTestGuardTests : IAsyncLifetime
{
    private const string Branch = "capataz/job-guard/s1";
    private const string Passes = "echo ok";

    private static readonly string ExistingTestIsOriginal = OperatingSystem.IsWindows()
        ? "findstr /c:original ExistingTests.cs"
        : "grep -q original ExistingTests.cs";

    private readonly TempDir _data = new("capataz-guard");
    private TempGitRepo _repo = null!;
    private WorktreeManager _worktrees = null!;
    private SqliteEventStore _store = null!;
    private DataPaths _paths = null!;
    private string _base = "";

    public async Task InitializeAsync()
    {
        _repo = await TempGitRepo.CreateAsync();
        _worktrees = new WorktreeManager(_repo.Git);
        _paths = new DataPaths(_data.Path);
        var hub = new TaskEventHub();
        var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={_paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.MigrateAsync();
        _store = new SqliteEventStore(factory, hub, TimeProvider.System);

        // The base has one existing test; the branch being repaired starts on it.
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, "ExistingTests.cs"), "original\n");
        await _repo.Git.RunCheckedAsync(_repo.Path, ["add", "-A"]);
        await _repo.Git.RunCheckedAsync(_repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "base"]);
        _base = (await _repo.Git.RunCheckedAsync(_repo.Path, ["rev-parse", "HEAD"])).Trim();
        var seed = Path.Combine(_data.Path, "seed");
        await _worktrees.CreateBranchWorktreeAsync(_repo.Path, seed, Branch, _base);
        await _worktrees.RemoveWorktreeAsync(_repo.Path, seed);
    }

    public Task DisposeAsync()
    {
        _repo.Dispose();
        _data.Dispose();
        return Task.CompletedTask;
    }

    private RepairEngine Engine(FakeWorkerOptions worker, bool testGuard = true)
    {
        var capataz = new CapatazOptions { TestGuard = testGuard };
        capataz.Repair.CleanCrossFamilyReset = false;
        var escalation = new FakeWorkerOptions { Name = "claude", FileName = worker.FileName, Content = worker.Content };
        return new RepairEngine(
            new WorkerRegistry([new FakeWorker(worker)]), new FakeWorker(escalation), _worktrees, new Verifier(_worktrees),
            _store, _paths, Options.Create(capataz));
    }

    private RepairRequest Request(string jobId, string command) => new(
        jobId, "s1", RepairKind.SubtaskBuild, _repo.Path, Branch, "Make the build pass", "fixer", command,
        [], ["error"], [], null, BaseCommit: _base);

    private static FakeWorkerOptions Writes(string file, string content) => new() { Name = "fixer", FileName = file, Content = content };

    private async Task<List<RepairFinished>> FinishedAsync(string jobId) =>
        [.. (await _store.ReadJobAsync(jobId)).Where(e => e.Type == JobEventTypes.RepairFinished).Select(e => e.GetPayload<RepairFinished>())];

    [Fact]
    public async Task A_repair_that_adds_a_skip_fails_the_attempt()
    {
        var engine = Engine(Writes("NewTests.cs", "[Fact(Skip = \"later\")]\npublic void It_works() { }\n"));

        var outcome = await engine.RepairAsync(Request("job-skip", Passes), null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        var finished = await FinishedAsync("job-skip");
        // The first attempt is the one the guard stops; the next ones find the same commit on the branch.
        Assert.NotEmpty(finished);
        Assert.False(finished[0].Succeeded);
        Assert.StartsWith("test tamper:", finished[0].Reason);
        Assert.DoesNotContain(finished, f => f.Succeeded);
    }

    [Fact]
    public async Task A_repair_that_adds_a_new_test_passes_the_guard()
    {
        var engine = Engine(Writes("NewTests.cs", "[Fact]\npublic void It_works() { Assert.True(true); }\n"));

        var outcome = await engine.RepairAsync(Request("job-new", Passes), null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Null(outcome.Reason);
    }

    [Fact]
    public async Task An_existing_test_the_repair_edited_is_verified_as_in_the_base()
    {
        var engine = Engine(Writes("ExistingTests.cs", "tampered\n"));

        var outcome = await engine.RepairAsync(Request("job-edit", ExistingTestIsOriginal), null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Equal(outcome.Commit, await _worktrees.ResolveCommitAsync(_repo.Path, Branch));
    }

    [Fact]
    public async Task With_the_guard_off_the_edited_test_is_verified_as_it_is()
    {
        var engine = Engine(Writes("ExistingTests.cs", "tampered\n"), testGuard: false);

        var outcome = await engine.RepairAsync(Request("job-off", ExistingTestIsOriginal), null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
    }
}

/// <summary>The job runner's test guard at integration: the edited test is verified as in the base and the critic is told about it.</summary>
public sealed class JobRunnerTestGuardTests
{
    private static readonly TimeSpan TestTimeout = TestTimeouts.Flow;

    private static readonly string ExistingTestIsOriginal = OperatingSystem.IsWindows()
        ? "findstr /c:original ExistingTests.cs"
        : "grep -q original ExistingTests.cs";

    private static JobRunner Runner(CoreHarness h, IDiffCritic? critic = null)
    {
        var options = Options.Create(h.Options);
        return new JobRunner(
            new FakeLead(), h.Scheduler, h.Store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(h.Worktrees, h.Paths, h.Store),
            new JobVerifier(new Verifier(h.Worktrees), h.Worktrees, h.Store, options, h.Paths),
            h.Repair, h.Worktrees, h.Paths, h.Guard, policy: h.Policy, critic: critic);
    }

    /// <summary>A repository whose base commit has <c>ExistingTests.cs</c>, and a job whose only worker is the one that rewrites it.</summary>
    private static async Task<(string JobId, JobCreated Job)> JobAsync(
        CoreHarness h, TempGitRepo repo, string testCommand, bool review = false)
    {
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "ExistingTests.cs"), "original\n");
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "base"]);
        var baseCommit = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
        return await h.CreateJobAsync(repo, configure: j => j with
        {
            SkipPlan = true, AllowedWorkers = ["fake-edit"], BaseCommit = baseCommit, TestCommand = testCommand, Review = review,
        });
    }

    private static FakeWorkerOptions Editor(string content) => new() { Name = "fake-edit", FileName = "ExistingTests.cs", Content = content };

    [Fact]
    public async Task An_edited_existing_test_is_verified_as_in_the_base_and_again_with_the_branchs_own_tests()
    {
        using var repo = await TempGitRepo.CreateAsync();
        // The edited test still has the original line, so it passes restored to the base and as the worker left it.
        await using var h = await CoreHarness.CreateAsync(2, Editor("original\nextra\n"));
        var (jobId, job) = await JobAsync(h, repo, ExistingTestIsOriginal);

        await Runner(h).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var events = await h.JobStreamEventsAsync(jobId);
        var state = JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);
        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.Empty(h.Repair.Calls);
        var guarded = Assert.Single(events, e => e.Type == EventTypes.TestsGuarded).GetPayload<TestsGuarded>();
        Assert.Equal("ExistingTests.cs", Assert.Single(guarded.Restored));
        Assert.Empty(guarded.Findings);
    }

    [Fact]
    public async Task A_skipped_test_goes_to_the_integration_repair_with_the_reason()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Editor("[Fact(Skip = \"x\")]\n"));
        var (jobId, job) = await JobAsync(h, repo, "echo ok");

        await Runner(h).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var request = Assert.Single(h.Repair.Calls);
        Assert.Equal(RepairKind.IntegrationTest, request.Kind);
        Assert.Equal(job.BaseCommit, request.BaseCommit);
        Assert.StartsWith("test tamper:", Assert.Single(request.FailureOutputTail));
    }

    [Fact]
    public async Task The_critic_is_told_which_existing_tests_were_modified()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Editor("tampered\n"));
        var critic = new RecordingCritic();
        var (jobId, job) = await JobAsync(h, repo, "echo ok", review: true);

        await Runner(h, critic).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var call = Assert.Single(critic.Calls);
        Assert.NotNull(call.ModifiedTests);
        Assert.Equal("ExistingTests.cs", Assert.Single(call.ModifiedTests));
    }

    private sealed class RecordingCritic : IDiffCritic
    {
        private readonly List<CriticRequest> _calls = [];

        public IReadOnlyList<CriticRequest> Calls
        {
            get { lock (_calls) return [.. _calls]; }
        }

        public Task<CriticReview?> ReviewAsync(CriticRequest request, CancellationToken ct)
        {
            lock (_calls)
                _calls.Add(request);
            return Task.FromResult<CriticReview?>(new CriticReview(true, "ok", [], "codex", 1));
        }
    }
}
