using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Cli;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>
/// /corrigir: a correction reaches the worker of a running subtask without cancelling the job. A worker that cannot
/// take it in-session is restarted in the same worktree, keeping its changes, with the correction in its prompt.
/// </summary>
public class SteerTests
{
    private static readonly TimeSpan TestTimeout = TestTimeouts.Flow;

    private static RouteDecision Route(string worker) => new(false, worker, null, null, false, "reason", "haiku");

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Steering_an_unknown_job_or_subtask_is_404_and_a_finished_one_is_409()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var worker = new SteerableWorker(hangFirst: false);
        using var factory = new CapatazFactory();
        using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IWorker>(worker)));
        using var client = host.CreateClient();

        var unknown = await client.PostAsJsonAsync("/jobs/nope/subtasks/S1/steer", new { text = "x" });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        var job = await RunJobAsync(host, repo, worker);
        var done = await WaitAsync(host, job.Id, s => s.IsTerminal);
        Assert.Equal(JobStatus.Completed, done.Status);
        var sid = Assert.Single(done.Subtasks).Id;

        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PostAsJsonAsync($"/jobs/{job.Id}/subtasks/nope/steer", new { text = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.PostAsJsonAsync($"/jobs/{job.Id}/subtasks/{sid}/steer", new { text = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/jobs/{job.Id}/steer", new { text = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync($"/jobs/{job.Id}/subtasks/{sid}/steer", new { text = " " })).StatusCode);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_worker_without_in_session_steering_restarts_with_the_correction_and_keeps_its_changes()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var worker = new SteerableWorker(hangFirst: true);
        using var factory = new CapatazFactory();
        using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IWorker>(worker)));
        using var client = host.CreateClient();

        var job = await RunJobAsync(host, repo, worker);
        await worker.FirstStarted.Task.WaitAsync(TestTimeout);
        var running = await WaitAsync(host, job.Id, s => s.Subtasks.Any(t => t.Status == SubtaskStatus.Running));
        var subtask = Assert.Single(running.Subtasks);
        var registry = host.Services.GetRequiredService<WorkerSteeringRegistry>();
        var deadline = DateTime.UtcNow + TestTimeout;
        while (!registry.IsRunning(subtask.TaskId!) && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        var response = await client.PostAsJsonAsync($"/jobs/{job.Id}/subtasks/{subtask.Id}/steer", new { text = "use the new API" });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(SteerMethods.Restart, body.GetProperty("method").GetString());
        Assert.Equal(subtask.Id, body.GetProperty("subtaskId").GetString());

        var done = await WaitAsync(host, job.Id, s => s.IsTerminal);
        Assert.True(done.Status == JobStatus.Completed, done.Reason);
        Assert.Equal(2, worker.Prompts.Count);
        Assert.DoesNotContain("Correction from the user:", worker.Prompts[0]);
        Assert.Contains("Correction from the user:", worker.Prompts[1]);
        Assert.Contains("use the new API", worker.Prompts[1]);
        // The second run started in the worktree the first one left, and both runs' work was committed.
        Assert.True(worker.SawFirstFile);
        var files = Assert.Single(done.Subtasks).Files;
        Assert.Contains("first.txt", files);
        Assert.Contains("second.txt", files);

        var events = await host.Services.GetRequiredService<IEventStore>().ReadJobAsync(job.Id);
        var steered = Assert.Single(events, e => e.Type == JobEventTypes.SubtaskSteered).GetPayload<SubtaskSteered>();
        Assert.Equal(new SubtaskSteered(subtask.Id, subtask.TaskId!, "use the new API", SteerMethods.Restart), steered);
        Assert.Equal(subtask.Id, events.Single(e => e.Type == JobEventTypes.SubtaskSteered).SubtaskId);
    }

    [Fact]
    public void A_correction_a_worker_accepted_goes_to_its_session_and_a_late_one_restarts_it()
    {
        var steering = new WorkerSteering();
        using var run = new CancellationTokenSource();
        Assert.Empty(steering.BeginRun(run));

        steering.Accept(SteerMethods.TurnInterrupt);
        Assert.Equal(SteerMethods.TurnInterrupt, steering.Post("first"));
        Assert.False(steering.TryFinish()); // the worker must read it first
        Assert.True(steering.Corrections.TryRead(out var read));
        Assert.Equal("first", read);
        Assert.True(steering.TryFinish());

        // The worker is returning: a correction now restarts the run instead of being lost.
        Assert.Equal(SteerMethods.Restart, steering.Post("second"));
        Assert.True(run.IsCancellationRequested);
        Assert.True(steering.EndRun());
        using var next = new CancellationTokenSource();
        Assert.Equal(["first", "second"], steering.BeginRun(next));
        Assert.False(steering.EndRun());
        Assert.Null(steering.Post("too late"));
    }

    [Fact]
    public void A_worker_that_cannot_apply_an_accepted_correction_asks_for_a_restart_that_carries_it()
    {
        var steering = new WorkerSteering();
        using var run = new CancellationTokenSource();
        steering.BeginRun(run);
        steering.Accept(SteerMethods.TurnInterrupt);
        steering.Post("use B");

        steering.Restart();

        Assert.True(steering.EndRun());
        using var next = new CancellationTokenSource();
        Assert.Equal(["use B"], steering.BeginRun(next));
        Assert.False(steering.Corrections.TryRead(out _));
    }

    [Fact]
    public void The_restart_prompt_keeps_the_original_and_adds_the_corrections()
    {
        var prompt = WorkerSteering.WithCorrections("Do it.\n\n" + WorkerPrompts.EditOnly, ["use A", "not B"]);

        Assert.StartsWith("Do it.", prompt);
        Assert.Contains("Correction from the user:\n- use A\n- not B", prompt);
        Assert.EndsWith(WorkerPrompts.EditOnly, prompt);
        Assert.Equal("Same", WorkerSteering.WithCorrections("Same", []));
    }

    [Theory]
    [InlineData("restart", "worker restarted")]
    [InlineData("turn_interrupt", "turn interrupted")]
    [InlineData("session_cancel", "prompt cancelled")]
    public void The_cli_renders_a_correction_with_its_subtask_method_and_text(string method, string expected)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { subtaskId = "S1", taskId = "t", text = "use the new API", method }));

        var line = EventRenderer.Describe(JobEventTypes.SubtaskSteered, doc.RootElement);

        Assert.Equal($"correction sent to S1 ({expected}): use the new API", line);
        Assert.Contains(JobEventTypes.SubtaskSteered, LiveRenderer.Milestones);
    }

    [Theory]
    [InlineData("use X", null, "use X")]
    [InlineData("@T2 use X", "T2", "use X")]
    [InlineData("@T2", "T2", null)]
    [InlineData(null, null, null)]
    public void The_interactive_command_takes_an_optional_subtask(string? arg, string? subtask, string? text)
    {
        Assert.Equal((subtask, text), InteractiveSession.ParseSteer(arg));
    }

    private static Task<JobState> RunJobAsync(IServiceProvider host, TempGitRepo repo, IWorker worker) =>
        host.GetRequiredService<JobService>().CreateFromAsync(new JobCreated(
            repo.Path, "Write the files", null, null, [worker.Name], "HEAD", repo.InitialCommit, false, SkipPlan: true,
            Decision: Route(worker.Name)));

    private static Task<JobState> RunJobAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> host, TempGitRepo repo, IWorker worker) =>
        RunJobAsync(host.Services, repo, worker);

    private static async Task<JobState> WaitAsync(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> host, string jobId, Func<JobState, bool> condition)
    {
        var jobs = host.Services.GetRequiredService<JobService>();
        var deadline = DateTime.UtcNow + TestTimeout;
        while (true)
        {
            var state = (await jobs.GetAsync(jobId))!;
            if (condition(state))
                return state;
            Assert.True(DateTime.UtcNow < deadline, $"Job {jobId} did not reach the expected state (status {state.Status}).");
            await Task.Delay(50);
        }
    }

    /// <summary>
    /// First run: writes first.txt and, with <c>hangFirst</c>, waits until cancelled. Later runs: note whether
    /// first.txt is there and write second.txt.
    /// </summary>
    private sealed class SteerableWorker(bool hangFirst) : IWorker
    {
        public string Name => "fake-steer";
        public List<string> Prompts { get; } = [];
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool SawFirstFile { get; private set; }

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            lock (Prompts)
                Prompts.Add(prompt);
            if (Prompts.Count == 1)
            {
                await File.WriteAllTextAsync(Path.Combine(workingDirectory, "first.txt"), "first\n", CancellationToken.None);
                FirstStarted.TrySetResult();
                if (hangFirst)
                {
                    try
                    {
                        await Task.Delay(Timeout.Infinite, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        return new WorkerResult(-1, null, null, false, true, TimeSpan.FromMilliseconds(1));
                    }
                }
                return new WorkerResult(0, null, "Wrote first.txt.", false, false, TimeSpan.Zero);
            }

            SawFirstFile = File.Exists(Path.Combine(workingDirectory, "first.txt"));
            await File.WriteAllTextAsync(Path.Combine(workingDirectory, "second.txt"), "second\n", CancellationToken.None);
            return new WorkerResult(0, null, "Wrote second.txt.", false, false, TimeSpan.Zero);
        }
    }
}
