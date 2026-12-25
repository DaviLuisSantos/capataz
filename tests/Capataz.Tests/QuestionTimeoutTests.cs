using System.Collections.Concurrent;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>The time limit a worker receives: one option for question jobs, another for jobs that change files.</summary>
public class QuestionTimeoutTests
{
    /// <summary>Records the time limit of each run and answers; with <paramref name="writes"/> it also leaves a file behind.</summary>
    private sealed class LimitWorker(bool writes = false) : IWorker
    {
        public string Name => "fake-limit";

        public ConcurrentQueue<TimeSpan> Limits { get; } = new();

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            Limits.Enqueue(timeLimit);
            if (writes)
                await File.WriteAllTextAsync(Path.Combine(workingDirectory, "stray.txt"), "stray\n", cancellationToken);
            return new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), "The answer.", false, false, TimeSpan.Zero);
        }
    }

    [Fact]
    public void The_question_limit_defaults_to_three_minutes()
    {
        Assert.Equal(180, new CapatazOptions().QuestionTimeoutSeconds);
        Assert.Equal(900, new CapatazOptions().SubtaskTimeoutSeconds);
    }

    [Theory]
    [InlineData(true, 123)]
    [InlineData(false, 456)]
    [Trait("Category", "Slow")]
    public async Task A_scheduled_job_gives_the_worker_the_limit_of_its_type(bool question, int expectedSeconds)
    {
        using var repo = await TempGitRepo.CreateAsync();
        var worker = new LimitWorker();
        await using var harness = await CoreHarness.CreateAsync(2, [worker]);
        harness.Options.QuestionTimeoutSeconds = 123;
        harness.Options.SubtaskTimeoutSeconds = 456;
        var (jobId, job) = await harness.CreateJobAsync(repo, configure: j => j with
        {
            AllowedWorkers = [worker.Name], Question = question, SkipPlan = true,
        });

        await harness.CreateJobRunner(new FakeLead()).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), Assert.Single(worker.Limits));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_direct_answer_and_its_second_attempt_use_the_configured_question_limit()
    {
        // The file left in the repository folder makes the question be answered again in the shared worktree.
        var worker = new LimitWorker(writes: true);
        using var root = new CapatazFactory();
        root.Settings["Capataz:Workers:fake-limit:AnswersInPlace"] = "true";
        root.Settings["Capataz:QuestionTimeoutSeconds"] = "123";
        root.Settings["Capataz:SubtaskTimeoutSeconds"] = "456";
        using var factory = root.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<IWorker>(worker)));
        using var client = factory.CreateClient();
        using var repo = await TempGitRepo.CreateAsync();

        var created = await client.CreateJobAsync(new
        {
            repoPath = repo.Path, prompt = "What is in the readme?", question = true,
            allowedWorkers = new[] { worker.Name }, effort = "low",
        });
        var frames = await client.ReadJobEventsAsync(created.Id);
        var job = await client.GetJobAsync(created.Id);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.DoesNotContain(frames, f => f.Event == JobEventTypes.PlanCreated);
        Assert.Equal(2, worker.Limits.Count);
        Assert.All(worker.Limits, limit => Assert.Equal(TimeSpan.FromSeconds(123), limit));
    }
}
