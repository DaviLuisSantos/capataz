using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>A person has a running subtask run again: another worker takes it over and the job goes on.</summary>
public class SubtaskRetryTests
{
    /// <summary>Writes half.txt and only ends when it is stopped.</summary>
    private sealed class HangingWorker : IWorker
    {
        public string Name => "hanging";
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            await File.WriteAllTextAsync(Path.Combine(workingDirectory, "half.txt"), "half\n", CancellationToken.None);
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("The worker was never stopped.");
        }
    }

    /// <summary>Writes first.txt in its first run and rest.txt in the next, noting what that one found.</summary>
    private sealed class HeirWorker : IWorker
    {
        private int _runs;

        public string Name => "heir";
        public string? Found { get; private set; }
        public string? Moves { get; private set; }
        public WorkerSettings? Settings { get; private set; }

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            var file = _runs++ == 0 ? "first.txt" : "rest.txt";
            if (_runs > 1)
            {
                string[] all = ["first.txt", "half.txt"];
                Found = string.Join(' ', all.Where(f => File.Exists(Path.Combine(workingDirectory, f))));
                Moves = await new GitClient().RunCheckedAsync(workingDirectory, ["reflog", "--format=%gs"], cancellationToken);
                Settings = settings;
            }
            await File.WriteAllTextAsync(Path.Combine(workingDirectory, file), "done\n", cancellationToken);
            return new WorkerResult(0, null, "Done.", false, false, TimeSpan.Zero);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Slow")]
    public async Task A_retry_hands_the_running_subtask_to_another_worker_without_failing_the_job(bool fromScratch)
    {
        using var repo = await TempGitRepo.CreateAsync();
        var hanging = new HangingWorker();
        var heir = new HeirWorker();
        using var factory = new CapatazFactory();
        using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddSingleton<IWorker>(hanging).AddSingleton<IWorker>(heir)));
        using var client = host.CreateClient();
        // B starts on top of A, so its retry goes through the merge of a dependency under the partial work.
        var plan = new Plan(
        [
            new Subtask("A", "Title A", "Do A", ["first.txt"], [], "done", heir.Name),
            new Subtask("B", "Title B", "Do B", ["half.txt", "rest.txt"], ["A"], "done", hanging.Name),
        ]);
        var job = await host.Services.GetRequiredService<JobService>().CreateFromAsync(new JobCreated(
            repo.Path, "Write the files", null, null, [hanging.Name, heir.Name], "HEAD", repo.InitialCommit, false, SkipPlan: true,
            // Only the workers of the test: an automatic choice would run a real one of this machine.
            Decision: new RouteDecision(false, hanging.Name, null, null, false, "reason", "haiku", AutoWorkers: false), Caller: new CallerSpec(Plan: plan)));
        await hanging.Started.Task.WaitAsync(TestTimeouts.Flow);
        var url = $"/jobs/{job.Id}/subtasks/B/retry";

        var unknown = await client.PostAsJsonAsync(url, new { worker = "nobody" });
        // Started from scratch, without a worker: the policy picks the next one.
        var accepted = await client.PostAsJsonAsync(url, fromScratch
            ? new { worker = (string?)null, model = (string?)null, fromScratch }
            : new { worker = (string?)"HEIR", model = (string?)"big", fromScratch });

        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.True((await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ok").GetBoolean());
        var done = await WaitForEndAsync(host, job.Id);
        Assert.True(done.Status == JobStatus.Completed, done.Reason);
        Assert.Equal(fromScratch ? "first.txt" : "first.txt half.txt", heir.Found);
        Assert.Equal(fromScratch ? null : "big", heir.Settings?.Model);
        Assert.Equal(fromScratch ? ["rest.txt"] : ["half.txt", "rest.txt"], done.Subtasks.Single(s => s.Id == "B").Files);

        var events = await host.Services.GetRequiredService<IEventStore>().ReadJobAsync(job.Id);
        Assert.Equal(
            new SubtaskRetryRequested("B", fromScratch ? null : "heir", fromScratch ? null : "big", null, fromScratch),
            Assert.Single(events, e => e.Type == JobEventTypes.SubtaskRetryRequested).GetPayload<SubtaskRetryRequested>());
        Assert.Equal(SubtaskRetryRegistry.Reason,
            Assert.Single(events, e => e.Type == EventTypes.TaskFailed).GetPayload<TaskFailed>().Reason);
        Assert.Equal(["hanging from nobody", fromScratch ? "heir from nobody" : "heir from hanging"], events
            .Where(e => e.Type == JobEventTypes.SubtaskScheduled).Select(e => e.GetPayload<SubtaskScheduled>())
            .Where(s => s.SubtaskId == "B").Select(s => $"{s.Worker} from {s.ContinuesFrom ?? "nobody"}"));
        // The branch never went back to the base commit, where a crash would lose the partial work.
        if (!fromScratch)
            Assert.DoesNotContain("moving to", heir.Moves);

        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(url, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/jobs/{job.Id}/subtasks/nope/retry", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/jobs/nope/subtasks/B/retry", new { })).StatusCode);
    }

    private static async Task<JobState> WaitForEndAsync(WebApplicationFactory<Program> host, string jobId)
    {
        var jobs = host.Services.GetRequiredService<JobService>();
        var deadline = DateTime.UtcNow + TestTimeouts.Flow;
        while (true)
        {
            var state = (await jobs.GetAsync(jobId))!;
            if (state.IsTerminal)
                return state;
            Assert.True(DateTime.UtcNow < deadline, $"Job {jobId} did not end (status {state.Status}).");
            await Task.Delay(50);
        }
    }
}
