using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>
/// A verification that only passed with the tests the guard restored, or after a repair that undid the worker's change, is not
/// a green: the job needs a human.
/// </summary>
public sealed class GuardFalseGreenTests
{
    private static readonly TimeSpan TestTimeout = TestTimeouts.Flow;

    private static readonly string ExistingTestIsOriginal = OperatingSystem.IsWindows()
        ? "findstr /c:original ExistingTests.cs"
        : "grep -q original ExistingTests.cs";

    private static readonly string ProductionIsGood = OperatingSystem.IsWindows()
        ? "findstr /c:good Production.cs"
        : "grep -q good Production.cs";

    private static FakeWorkerOptions Writes(string file, string content) => new() { Name = "fake-edit", FileName = file, Content = content };

    /// <summary>A repository whose base commit has a test and a production file, and a job that edits them with one worker.</summary>
    private static async Task<(string JobId, JobCreated Job)> JobAsync(CoreHarness h, TempGitRepo repo, string testCommand)
    {
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "ExistingTests.cs"), "original\n");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "Production.cs"), "good\n");
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "base"]);
        var baseCommit = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
        return await h.CreateJobAsync(repo, configure: j => j with
        {
            SkipPlan = true, AllowedWorkers = ["fake-edit"], BaseCommit = baseCommit, TestCommand = testCommand,
            EscalateOnFailure = true,
        });
    }

    private static async Task<(JobState State, RecordingEscalator Escalator)> RunAsync(CoreHarness h, string jobId, JobCreated job)
    {
        var escalator = new RecordingEscalator();
        await h.CreateJobRunner(new FakeLead(), escalator: escalator)
            .RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);
        return (JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow), escalator);
    }

    /// <summary>A repair that writes <paramref name="file"/> on the branch it is asked to repair and reports success.</summary>
    private static Func<RepairRequest, RepairOutcome> RepairWriting(CoreHarness h, string file, string content) => request =>
    {
        using var dir = new TempDir("capataz-fg");
        var path = Path.Combine(dir.Path, "wt");
        h.Worktrees.CreateWorktreeOnBranchAsync(request.RepoPath, path, request.Branch).GetAwaiter().GetResult();
        try
        {
            File.WriteAllText(Path.Combine(path, file), content);
            var commit = h.Worktrees.CommitAllAsync(path, "repair").GetAwaiter().GetResult();
            return FakeRepairEngine.Success(commit!.Commit);
        }
        finally
        {
            h.Worktrees.RemoveWorktreeAsync(request.RepoPath, path).GetAwaiter().GetResult();
        }
    };

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_branch_that_only_passes_with_the_restored_tests_needs_a_human()
    {
        using var repo = await TempGitRepo.CreateAsync();
        // Restored to the base the test says "original" and passes; as the worker left it, it does not.
        await using var h = await CoreHarness.CreateAsync(2, Writes("ExistingTests.cs", "tampered\n"));
        var (jobId, job) = await JobAsync(h, repo, ExistingTestIsOriginal);

        var (state, escalator) = await RunAsync(h, jobId, job);

        Assert.Equal(JobStatus.Failed, state.Status);
        Assert.Equal(JobRunner.NeedsHuman, state.FailureKind);
        Assert.Empty(h.Repair.Calls);
        Assert.Contains("falha nos próprios testes", Assert.Single(escalator.Calls).Reason);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_test_weakened_before_the_continuation_is_still_judged_by_the_original()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Writes("Production.cs", "good, more\n"));
        var (_, first) = await JobAsync(h, repo, ExistingTestIsOriginal);
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "ExistingTests.cs"), "tampered\n");
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-aqm", "left by the failed job"]);
        var left = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
        var (jobId, job) = await h.CreateJobAsync(repo, configure: _ => first with { BaseCommit = left, TestBase = first.BaseCommit });

        var (state, _) = await RunAsync(h, jobId, job);

        Assert.Equal(["ExistingTests.cs"], state.RestoredTests);
        Assert.Equal(JobRunner.NeedsHuman, state.FailureKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_continuation_that_only_allows_the_changed_test_verifies_and_delivers_the_work_left()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, new FakeWorkerOptions
        {
            Name = "fake-edit", MakeChanges = false, FinalMessage = "Nothing left to do.\n\nSTATUS: no_change - the test already asserts it",
        });
        var (_, first) = await JobAsync(h, repo, ExistingTestIsOriginal.Replace("original", "tampered", StringComparison.Ordinal));
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "ExistingTests.cs"), "tampered\n");
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-aqm", "left by the failed job"]);
        var left = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
        var (jobId, job) = await h.CreateJobAsync(repo, configure: _ => first with
        {
            BaseCommit = left, TestBase = first.BaseCommit, TestsMayChange = ["ExistingTests.cs"],
        });

        var (state, _) = await RunAsync(h, jobId, job);

        Assert.Equal((JobStatus.Completed, left, false), (state.Status, state.IntegrationCommit, state.NoChanges));
        Assert.Contains(await h.Store.ReadJobAsync(jobId), e => e.Type == JobEventTypes.JobVerifyFinished);
        Assert.Contains("ExistingTests.cs", state.Warning);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_repair_that_undoes_the_workers_production_change_needs_a_human()
    {
        using var repo = await TempGitRepo.CreateAsync();
        // The worker breaks the production file; the "repair" passes by putting the base content back.
        await using var h = await CoreHarness.CreateAsync(2, Writes("Production.cs", "bad\n"));
        h.Repair.Handler = RepairWriting(h, "Production.cs", "good\n");
        var (jobId, job) = await JobAsync(h, repo, ProductionIsGood);

        var (state, escalator) = await RunAsync(h, jobId, job);

        Assert.Equal(JobStatus.Failed, state.Status);
        Assert.Equal(JobRunner.NeedsHuman, state.FailureKind);
        Assert.Equal(RepairKind.IntegrationTest, Assert.Single(h.Repair.Calls).Kind);
        var reason = Assert.Single(escalator.Calls).Reason;
        Assert.Contains("o reparo desfez a mudança do worker", reason);
        Assert.Contains("Production.cs", reason);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_repair_that_keeps_the_workers_production_change_is_approved()
    {
        using var repo = await TempGitRepo.CreateAsync();
        // The worker's change fails the tests; the repair fixes it without going back to the base.
        await using var h = await CoreHarness.CreateAsync(2, Writes("Production.cs", "bad\n"));
        h.Repair.Handler = RepairWriting(h, "Production.cs", "good, fixed\n");
        var (jobId, job) = await JobAsync(h, repo, ProductionIsGood);

        var (state, escalator) = await RunAsync(h, jobId, job);

        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.Single(h.Repair.Calls);
        Assert.Empty(escalator.Calls);
    }

    [Fact]
    public void OwnTestCommand_narrows_plain_dotnet_test_to_restored_cs_test_fixtures()
    {
        var overlay = new TestOverlay("base", [
            "src/Capataz.Web/src/activity.test.ts",
            "tests/Capataz.Tests/PromptSubmissionTests.cs",
            "tests/Capataz.Tests/PromptSubmissionTests.cs",
        ]);

        var cmd = JobRunner.OwnTestCommand("dotnet test tests/Capataz.Tests/Capataz.Tests.csproj", overlay);

        Assert.Equal(
            "dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter \"FullyQualifiedName~PromptSubmissionTests\"",
            cmd);
    }

    [Fact]
    public void OwnTestCommand_keeps_full_command_when_non_test_cs_or_filter_or_non_dotnet_test()
    {
        var withHelper = new TestOverlay("base", [
            "tests/Capataz.Tests/Support/CoreHarness.cs",
            "tests/Capataz.Tests/PromptSubmissionTests.cs",
        ]);
        const string plain = "dotnet test tests/Capataz.Tests/Capataz.Tests.csproj";
        Assert.Equal(plain, JobRunner.OwnTestCommand(plain, withHelper));

        var withOnlyTs = new TestOverlay("base", ["src/Capataz.Web/src/activity.test.ts"]);
        Assert.Equal(plain, JobRunner.OwnTestCommand(plain, withOnlyTs));

        const string filtered = "dotnet test --filter Foo";
        var validOverlay = new TestOverlay("base", ["tests/Capataz.Tests/PromptSubmissionTests.cs"]);
        Assert.Equal(filtered, JobRunner.OwnTestCommand(filtered, validOverlay));

        const string build = "dotnet build Capataz.sln";
        Assert.Equal(build, JobRunner.OwnTestCommand(build, validOverlay));
    }

    private sealed class RecordingEscalator : IJobEscalator
    {
        public List<(string JobId, string Reason)> Calls { get; } = [];

        public Task<string?> EscalateAsync(string jobId, JobCreated job, string reason, IReadOnlyList<string> lastOutput, CancellationToken ct)
        {
            lock (Calls)
                Calls.Add((jobId, reason));
            return Task.FromResult<string?>("next-job");
        }
    }
}
