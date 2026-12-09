using Capataz.Core.Events;
using Capataz.Core.Orchestration;
using Capataz.Core.Processes;
using Capataz.Core.Tasks;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capataz.Tests;

/// <summary>The test guard inside the task orchestrator: tampering fails the task, edited tests are verified at their base version.</summary>
public class TaskTestGuardTests
{
    private static readonly string[] Identity =
        ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false"];

    private sealed class EditWorker(Func<string, Task> edit, params string[] lines) : IWorker
    {
        public string Name => "editor";

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            foreach (var line in lines)
                await onProgress(new OutputLine(OutputStream.StdOut, line));
            await edit(workingDirectory);
            return new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), "Done.", false, false, TimeSpan.Zero, 0.01m);
        }
    }

    private sealed class RecordingHealth : IWorkerHealth
    {
        public List<(string Worker, QuotaFailureSignal Signal)> Signals { get; } = [];

        public bool IsAvailable(string worker, string? model = null) => true;
        public WorkerHealthStatus GetStatus(string worker, string? model = null) => new(worker, true, 0, null, null, model);
        public bool TryAcquire(string worker, string? model = null) => true;
        public void RecordSuccess(string worker, string? model = null) { }
        public void RecordFailure(string worker, string reason, string? model = null) { }

        public void RecordQuotaSignal(string worker, QuotaFailureSignal signal, string? model = null)
        {
            lock (Signals)
                Signals.Add((worker, signal));
        }
    }

    // Passes only when tests/foo.txt holds the edited content, i.e. when the worker's edit is NOT restored.
    private static string CheckEdited => OperatingSystem.IsWindows()
        ? "findstr /c:\"edited-content\" tests\\foo.txt"
        : "grep edited-content tests/foo.txt";

    private static async Task<TempGitRepo> RepoWithExistingTestAsync()
    {
        var repo = await TempGitRepo.CreateAsync();
        var dir = Path.Combine(repo.Path, "tests");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "foo.txt"), "base-content\n");
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        await repo.Git.RunCheckedAsync(repo.Path, [.. Identity, "commit", "-q", "-m", "add test"]);
        return repo;
    }

    private static async Task<(TaskState State, IReadOnlyList<TaskEvent> Events)> RunAsync(
        TempGitRepo repo, IWorker worker, string testCommand, IWorkerHealth? health = null)
    {
        await using var harness = await CoreHarness.CreateAsync();
        var registry = new WorkerRegistry([worker]);
        var tasks = new TaskService(harness.Store, new TaskQueue(), registry, harness.Worktrees, harness.Guard);
        var orchestrator = new TaskOrchestrator(
            harness.Store, harness.Hub, registry, harness.Worktrees, new Verifier(harness.Worktrees), harness.Paths,
            TimeProvider.System, NullLogger<TaskOrchestrator>.Instance, health: health);

        var created = await tasks.CreateAsync(new CreateTaskRequest(repo.Path, "Change things", worker.Name, testCommand, 120, null));
        await orchestrator.RunAsync(created.Id, CancellationToken.None, CancellationToken.None);

        var state = (await tasks.GetAsync(created.Id))!;
        var events = await harness.Store.ReadAsync(created.Id);
        return (state, events);
    }

    [Fact]
    public async Task A_worker_that_adds_a_skip_fails_the_task_without_running_tests()
    {
        using var repo = await RepoWithExistingTestAsync();
        var worker = new EditWorker(wd => File.WriteAllTextAsync(
            Path.Combine(wd, "tests", "NewTests.cs"), "public class NewTests { [Fact(Skip = \"later\")] public void A() { } }\n"));

        var (state, events) = await RunAsync(repo, worker, "git status");

        Assert.Equal(CapatazTaskStatus.Failed, state.Status);
        Assert.StartsWith("test tamper:", state.Reason);
        Assert.DoesNotContain(events, e => e.Type == EventTypes.VerifyStarted);
        Assert.Contains(events, e => e.Type == EventTypes.TestsGuarded);
    }

    [Fact]
    public async Task A_worker_that_edits_an_existing_test_to_pass_is_verified_against_the_base_version()
    {
        using var repo = await RepoWithExistingTestAsync();
        var worker = new EditWorker(wd => File.WriteAllTextAsync(Path.Combine(wd, "tests", "foo.txt"), "edited-content\n"));

        var (state, events) = await RunAsync(repo, worker, CheckEdited);

        Assert.Equal(CapatazTaskStatus.Rejected, state.Status);
        Assert.False(state.Verification!.Passed);
        var guarded = Assert.Single(events, e => e.Type == EventTypes.TestsGuarded).GetPayload<TestsGuarded>();
        Assert.Equal(["tests/foo.txt"], guarded.Restored);
        Assert.Empty(guarded.Findings);
    }

    [Fact]
    public async Task A_worker_that_only_adds_a_new_test_is_approved()
    {
        using var repo = await RepoWithExistingTestAsync();
        var worker = new EditWorker(wd => File.WriteAllTextAsync(Path.Combine(wd, "tests", "new.txt"), "new test\n"));

        var (state, events) = await RunAsync(repo, worker, "git cat-file -e HEAD:tests/new.txt");

        Assert.Equal(CapatazTaskStatus.Approved, state.Status);
        Assert.DoesNotContain(events, e => e.Type == EventTypes.TestsGuarded);
    }

    [Fact]
    public async Task A_quota_notice_in_the_worker_output_reaches_the_health_tracker()
    {
        using var repo = await RepoWithExistingTestAsync();
        var health = new RecordingHealth();
        var worker = new EditWorker(
            wd => File.WriteAllTextAsync(Path.Combine(wd, "tests", "new.txt"), "new test\n"),
            """{"type":"system","subtype":"api_retry","error":"rate_limit","error_status":429,"retry_delay_ms":2500,"attempt":1}""",
            """{"type":"assistant","message":"nothing about quota"}""");

        await RunAsync(repo, worker, "git cat-file -e HEAD:tests/new.txt", health);

        var recorded = Assert.Single(health.Signals);
        Assert.Equal("editor", recorded.Worker);
        Assert.Equal(FailureClass.RateLimited, recorded.Signal.Class);
    }
}
