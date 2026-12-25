using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Cli;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capataz.Tests;

/// <summary>End-to-end through the HTTP API with fake workers and a real git repository.</summary>
public class TaskFlowTests : IClassFixture<TaskFlowTests.Host>
{
    public sealed class Host : IDisposable
    {
        public CapatazFactory Factory { get; } = new();
        public HttpClient Client { get; }
        public Host() => Client = Factory.CreateClient();
        public void Dispose() => Factory.Dispose();
    }

    // Commands that pass or fail depending on what was committed, on any OS shell.
    private const string PassingTest = "git cat-file -e HEAD:FAKE_WORKER.txt";
    private const string FailingTest = "git cat-file -e HEAD:does-not-exist.txt";

    private readonly CapatazFactory _factory;
    private readonly HttpClient _client;

    public TaskFlowTests(Host host)
    {
        _factory = host.Factory;
        _client = host.Client;
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Approved_task_streams_events_and_exposes_diff()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var created = await _client.CreateTaskAsync(repo.Path, "fake-delayed", PassingTest, prompt: "Write the fake file");
        Assert.Equal("queued", created.Status);
        Assert.Equal($"capataz/{created.Id}", created.Branch);

        var frames = await _client.ReadEventsAsync(created.Id);
        Assert.Equal(ApiExtensions.HappyPath, frames.DurableTypes());
        Assert.Equal(["1", "2", "3", "4", "5", "6", "7", "8"], frames.Where(f => f.Id is not null).Select(f => f.Id!));
        Assert.Contains(frames, f => f.Event == EventTypes.WorkerOutput
            && f.Data.GetProperty("data").GetProperty("line").GetString()!.Contains("turn.completed"));
        Assert.Contains(frames, f => f.Event == EventTypes.VerifyOutput || f.Event == EventTypes.VerifyFinished);

        var task = await _client.GetTaskAsync(created.Id);
        Assert.Equal("approved", task.Status);
        Assert.Equal("verified and approved", task.Summary);
        Assert.Equal(new TokenUsage(10, 0, 0, 5, 0), task.WorkerResult!.Tokens);
        Assert.Equal(["FAKE_WORKER.txt"], task.Changes!.Files);
        Assert.True(task.Verification!.Passed);
        Assert.Equal(0, task.Verification.ExitCode);

        var diffResponse = await _client.GetAsync($"/tasks/{created.Id}/diff");
        Assert.Equal(HttpStatusCode.OK, diffResponse.StatusCode);
        var diff = await diffResponse.Content.ReadAsStringAsync();
        Assert.Contains("+++ b/FAKE_WORKER.txt", diff);
        Assert.Contains("+Prompt: Write the fake file", diff);

        // Worktrees are gone, the branch stays, the main checkout is untouched.
        Assert.False(Directory.Exists(_factory.Paths.TaskWorktree(created.Id)));
        Assert.False(Directory.Exists(_factory.Paths.VerifyWorktree(created.Id)));
        var wt = new WorktreeManager(repo.Git, Build.Reaper());
        Assert.True(await wt.BranchExistsAsync(repo.Path, task.Branch));
        Assert.False(File.Exists(Path.Combine(repo.Path, "FAKE_WORKER.txt")));

        // Raw worker output is in the per-task log file, not in the database.
        var log = await File.ReadAllLinesAsync(_factory.Paths.WorkerLog(created.Id));
        Assert.Contains(log, l => l.Contains("fake.file_written"));
        var stored = await _factory.Services.GetRequiredService<IEventStore>().ReadAsync(created.Id);
        Assert.DoesNotContain(stored, e => e.Type == EventTypes.WorkerOutput);

        // Reconnect with Last-Event-ID: only the later durable events are replayed, then the stream ends.
        var resumed = await _client.ReadEventsAsync(created.Id, lastEventId: 6);
        Assert.Equal([EventTypes.VerifyFinished, EventTypes.TaskCompleted], resumed.DurableTypes());
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Failing_tests_reject_the_task()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var created = await _client.CreateTaskAsync(repo.Path, "fake", FailingTest);
        var task = await _client.WaitForTerminalAsync(created.Id);

        Assert.Equal("rejected", task.Status);
        Assert.False(task.Verification!.Passed);
        Assert.NotEqual(0, task.Verification.ExitCode);
        Assert.NotNull(task.Changes);
        // The diff is still available for inspection.
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/tasks/{created.Id}/diff")).StatusCode);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Worker_timeout_fails_the_task()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var created = await _client.CreateTaskAsync(repo.Path, "fake-slow", PassingTest, timeoutSeconds: 1);
        var task = await _client.WaitForTerminalAsync(created.Id);

        Assert.Equal("failed", task.Status);
        Assert.Contains("timed out", task.Reason);
        Assert.True(task.WorkerResult!.TimedOut);
        Assert.Null(task.Changes);
        Assert.False(Directory.Exists(_factory.Paths.TaskWorktree(created.Id)));

        var diff = await _client.GetAsync($"/tasks/{created.Id}/diff");
        Assert.Equal(HttpStatusCode.Conflict, diff.StatusCode);
        Assert.Equal("application/problem+json", diff.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Running_task_can_be_cancelled()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var created = await _client.CreateTaskAsync(repo.Path, "fake-slow", PassingTest);
        await _client.WaitForAsync(created.Id, t => t.Status == "running");

        var cancel = await _client.PostAsync($"/tasks/{created.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);

        var task = await _client.WaitForTerminalAsync(created.Id);
        Assert.Equal("cancelled", task.Status);
        Assert.False(Directory.Exists(_factory.Paths.TaskWorktree(created.Id)));
        Assert.True(await new WorktreeManager(repo.Git, Build.Reaper()).BranchExistsAsync(repo.Path, task.Branch));

        var again = await _client.PostAsync($"/tasks/{created.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task Worker_that_answers_without_changes_fails_without_verification()
    {
        using var repo = await TempGitRepo.CreateAsync();
        // The test command would fail: it must not run.
        var created = await _client.CreateTaskAsync(repo.Path, "fake-noop", FailingTest);
        var task = await _client.WaitForTerminalAsync(created.Id);

        Assert.Equal("failed", task.Status);
        Assert.Contains("without changing any file", task.Reason);
        Assert.Null(task.Changes);
        Assert.Null(task.Verification);
        var events = await _factory.Services.GetRequiredService<IEventStore>().ReadAsync(created.Id);
        Assert.DoesNotContain(events, e => e.Type is EventTypes.TaskCompleted or EventTypes.VerifyStarted);
        Assert.Contains("without changing any file", events.Single(e => e.Type == EventTypes.TaskFailed).GetPayload<TaskFailed>().Reason);
    }

    /// <summary>Runs one task through the orchestrator with a worker that ends on <paramref name="finalMessage"/>.</summary>
    private static async Task<IReadOnlyList<TaskEvent>> RunWithAnswerAsync(
        string finalMessage, bool makeChanges, bool question = false, string? testCommand = null)
    {
        await using var h = await CoreHarness.CreateAsync();
        using var repo = await TempGitRepo.CreateAsync();
        var worker = new FakeWorker(new FakeWorkerOptions { MakeChanges = makeChanges, FinalMessage = finalMessage });
        var orchestrator = Build.TaskOrchestrator(h.Store, h.Hub, new WorkerRegistry([worker]), h.Worktrees,
            new Verifier(h.Worktrees), h.Paths, TimeProvider.System, NullLogger<TaskOrchestrator>.Instance);
        var id = Guid.NewGuid().ToString("N");
        var prompt = question ? "why?\n\n" + WorkerPrompts.ReadOnly : "change it";
        await h.Store.AppendAsync(id, EventTypes.TaskCreated,
            new TaskCreated(repo.Path, prompt, worker.Name, testCommand, 60, "HEAD", repo.InitialCommit));

        await orchestrator.RunAsync(id, CancellationToken.None, CancellationToken.None);

        return await h.Store.ReadAsync(id);
    }

    /// <summary>A worker that also writes in the user's checkout, outside its worktree.</summary>
    private sealed class StrayingWorker(string checkout) : IWorker
    {
        private readonly FakeWorker _inner = new();

        public string Name => _inner.Name;

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            await File.WriteAllTextAsync(Path.Combine(checkout, "stray.txt"), "stray", cancellationToken);
            return await _inner.RunAsync(workingDirectory, prompt, timeLimit, onProgress, cancellationToken, settings);
        }
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_change_in_the_checkout_is_recorded_and_the_task_ends_as_before()
    {
        await using var h = await CoreHarness.CreateAsync();
        using var repo = await TempGitRepo.CreateAsync();
        var worker = new StrayingWorker(repo.Path);
        var orchestrator = Build.TaskOrchestrator(h.Store, h.Hub, new WorkerRegistry([worker]), h.Worktrees,
            new Verifier(h.Worktrees), h.Paths, TimeProvider.System, NullLogger<TaskOrchestrator>.Instance);
        var id = Guid.NewGuid().ToString("N");
        await h.Store.AppendAsync(id, EventTypes.TaskCreated,
            new TaskCreated(repo.Path, "change it", worker.Name, null, 60, "HEAD", repo.InitialCommit));

        await orchestrator.RunAsync(id, CancellationToken.None, CancellationToken.None);

        var events = await h.Store.ReadAsync(id);
        var changed = events.Single(e => e.Type == EventTypes.CheckoutChanged).GetPayload<CheckoutChanged>();
        Assert.Equal(["stray.txt"], changed.Files);
        Assert.Equal(1, changed.Total);
        Assert.True(events.Single(e => e.Type == EventTypes.TaskCompleted).GetPayload<TaskCompleted>().Approved);
    }

    [Theory]
    [InlineData(true, false, null)]
    [InlineData(true, false, PassingTest)]
    [InlineData(false, true, null)]
    [Trait("Category", "Slow")]
    public async Task A_partial_success_records_what_is_left(bool makeChanges, bool question, string? testCommand)
    {
        var events = await RunWithAnswerAsync("Did half.\n\n**STATUS: partial** - the other half", makeChanges, question, testCommand);

        var completed = events.Single(e => e.Type == EventTypes.TaskCompleted).GetPayload<TaskCompleted>();
        Assert.True(completed.Approved);
        Assert.Equal("the other half", completed.Partial);
    }

    [Fact]
    public async Task A_partial_without_changes_fails_the_change_task()
    {
        var events = await RunWithAnswerAsync("Did half.\n\n**STATUS: partial** - the other half", makeChanges: false);

        Assert.DoesNotContain(events, e => e.Type == EventTypes.TaskCompleted);
        var failed = events.Single(e => e.Type == EventTypes.TaskFailed).GetPayload<TaskFailed>();
        Assert.Contains("without changing any file", failed.Reason);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Invalid_requests_return_problem_details()
    {
        using var notRepo = new TempDir();
        var response = await _client.PostAsJsonAsync("/tasks", new
        {
            repoPath = notRepo.Path,
            prompt = "",
            worker = "nope",
            testCommand = "x",
            timeoutSeconds = 0,
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        foreach (var field in new[] { "repoPath", "prompt", "worker", "timeoutSeconds" })
            Assert.True(errors.TryGetProperty(field, out _), $"missing error for {field}");

        var missing = await _client.GetAsync("/tasks/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("application/problem+json", missing.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/tasks/does-not-exist/events")).StatusCode);
    }
}

/// <summary>The CLI's <c>run --worker</c> against the real API, hosted in memory.</summary>
public class CliSingleTaskTests
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task Run_with_a_worker_creates_a_task_with_the_subtask_time_limit()
    {
        using var factory = new CapatazFactory();
        factory.Settings["Capataz:SubtaskTimeoutSeconds"] = "123";
        using var repo = await TempGitRepo.CreateAsync();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runner = new CliRunner(stdout, stderr, factory.Server.CreateHandler(), _ => Task.FromResult(false))
        {
            WorkingDirectory = repo.Path,
            ReconnectDelay = TimeSpan.FromMilliseconds(10),
        };
        using var cts = new CancellationTokenSource(TestTimeouts.Flow);

        var code = await runner.RunAsync(
            ["run", "do it", "--worker", "fake", "--test", "git cat-file -e HEAD:FAKE_WORKER.txt"], cts.Token);

        Assert.True(code == 0, $"exit {code}\n{stdout}\n{stderr}");
        var store = factory.Services.GetRequiredService<IEventStore>();
        var taskId = Assert.Single(await store.ListTaskIdsAsync());
        var created = (await store.ReadAsync(taskId)).Single(e => e.Type == EventTypes.TaskCreated).GetPayload<TaskCreated>();
        Assert.Equal(123, created.TimeoutSeconds);
    }
}

public class RecoveryTests
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task Tasks_in_progress_at_startup_become_failed_interrupted()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-data");
        const string taskId = "0000000000000000000000000000dead";

        using (var first = new CapatazFactory(data.Path))
        {
            var store = first.Services.GetRequiredService<IEventStore>();
            await store.AppendAsync(taskId, EventTypes.TaskCreated,
                new TaskCreated(repo.Path, "p", "fake", "x", 60, "HEAD", repo.InitialCommit));
            await store.AppendAsync(taskId, EventTypes.WorkerStarted, new WorkerStarted("fake"));
        }

        using var second = new CapatazFactory(data.Path);
        var task = await second.CreateClient().GetTaskAsync(taskId);
        Assert.Equal("failed", task.Status);
        Assert.Equal(CapatazInitializer.InterruptedReason, task.Reason);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Queued_tasks_are_enqueued_again_at_startup()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-data");
        const string taskId = "0000000000000000000000000000beef";

        using (var first = new CapatazFactory(data.Path))
        {
            var store = first.Services.GetRequiredService<IEventStore>();
            await store.AppendAsync(taskId, EventTypes.TaskCreated,
                new TaskCreated(repo.Path, "p", "fake", null, 60, "HEAD", repo.InitialCommit));
        }

        using var second = new CapatazFactory(data.Path);
        var task = await second.CreateClient().WaitForTerminalAsync(taskId);
        Assert.Equal("approved", task.Status);
        var events = await second.Services.GetRequiredService<IEventStore>().ReadAsync(taskId);
        Assert.DoesNotContain(events, e => e.Type == EventTypes.TaskFailed);
    }
}

public class QueueTests
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task Queued_task_is_cancelled_immediately()
    {
        using var factory = new CapatazFactory(); // MaxConcurrency = 2
        var client = factory.CreateClient();
        using var repo = await TempGitRepo.CreateAsync();

        var a = await client.CreateTaskAsync(repo.Path, "fake-slow", "x");
        var b = await client.CreateTaskAsync(repo.Path, "fake-slow", "x");
        var c = await client.CreateTaskAsync(repo.Path, "fake-slow", "x");
        await client.WaitForAsync(a.Id, t => t.Status == "running");
        await client.WaitForAsync(b.Id, t => t.Status == "running");
        Assert.Equal("queued", (await client.GetTaskAsync(c.Id)).Status);

        var cancel = await client.PostAsync($"/tasks/{c.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        Assert.Equal("cancelled", (await client.GetTaskAsync(c.Id)).Status);

        foreach (var id in new[] { a.Id, b.Id })
        {
            await client.PostAsync($"/tasks/{id}/cancel", null);
            Assert.Equal("cancelled", (await client.WaitForTerminalAsync(id)).Status);
        }
        // c never ran: no worktree event.
        var events = await factory.Services.GetRequiredService<IEventStore>().ReadAsync(c.Id);
        Assert.Equal([EventTypes.TaskCreated, EventTypes.TaskCancelled], events.Select(e => e.Type));
    }
}
