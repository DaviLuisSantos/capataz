using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Processes;
using Capataz.Core.Streaming;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>Direct answers: a question read in the repository folder, without plan, worktree or branch.</summary>
public class DirectAnswerTests : IClassFixture<DirectAnswerTests.Host>
{
    public sealed class Host : IDisposable
    {
        public CapatazFactory Factory { get; } = new();
        public HttpClient Client { get; }

        public Host()
        {
            // "fake-noop" only answers; "fake-a" writes a.txt where it runs.
            foreach (var worker in new[] { "fake-noop", "fake-a" })
                Factory.Settings[$"Capataz:Workers:{worker}:AnswersInPlace"] = "true";
            Client = Factory.CreateClient();
        }

        public void Dispose() => Factory.Dispose();
    }

    private readonly CapatazFactory _factory;
    private readonly HttpClient _client;

    public DirectAnswerTests(Host host)
    {
        _factory = host.Factory;
        _client = host.Client;
        _factory.Lead.Reset();
    }

    // The effort is what gives the job a routing decision with the router off.
    private async Task<(JobState Job, List<SseFrame> Frames)> AskAsync(string repo, string worker, string? baseRef = null)
    {
        var created = await _client.CreateJobAsync(new
        {
            repoPath = repo,
            prompt = "What is in the readme?",
            question = true,
            allowedWorkers = new[] { worker },
            effort = "low",
            baseRef,
        });
        var frames = await _client.ReadJobEventsAsync(created.Id);
        return (await _client.GetJobAsync(created.Id), frames);
    }

    private static async Task<string> GitAsync(TempGitRepo repo, params string[] args) =>
        (await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", .. args])).Trim();

    [Fact]
    public async Task A_question_is_answered_in_the_repository_folder()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var (job, frames) = await AskAsync(repo.Path, "fake-noop");

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal("Nothing to do.", job.Answer);
        Assert.Equal("answer", job.Decision!.Exit);
        Assert.Null(job.Plan);
        Assert.Empty(job.Subtasks);
        Assert.Null(job.IntegrationBranch);
        Assert.Equal(10, job.Tokens.InputTokens);
        Assert.Equal(0, _factory.Lead.Calls);
        var route = Assert.Single(job.Routes);
        Assert.Equal("answer", route.Target);
        Assert.Equal(("fake-noop", "low", RouteReasons.Request), (route.Route.Worker, route.Route.Effort, route.Route.Reason));

        string[] forbidden =
        [
            JobEventTypes.PlanRequested, JobEventTypes.PlanCreated, EventTypes.WorktreeCreated, EventTypes.ChangesCommitted,
        ];
        Assert.DoesNotContain(frames, f => forbidden.Contains(f.Event));
        // The question worktree is per repository; the other tests of the class leave theirs.
        Assert.Empty(Directory.EnumerateFileSystemEntries(_factory.Paths.WorktreesDirectory));
        Assert.False(Directory.Exists(_factory.Paths.QuestionWorktree(job.RepoPath)));
        Assert.Equal("", await GitAsync(repo, "branch", "--list", "capataz/*"));
        Assert.Equal(repo.InitialCommit, await GitAsync(repo, "rev-parse", "HEAD"));
        Assert.Equal("", await GitAsync(repo, "status", "--porcelain"));
    }

    [Fact]
    public async Task A_worker_that_writes_a_file_is_answered_again_in_the_shared_worktree()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var (job, _) = await AskAsync(repo.Path, "fake-a");

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        // Nothing in the user's folder is reverted.
        Assert.True(File.Exists(Path.Combine(repo.Path, "a.txt")));
        Assert.Equal("", await GitAsync(repo, "branch", "--list", "capataz/*"));
        Assert.Equal(repo.InitialCommit, await GitAsync(repo, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task Without_the_shared_worktree_a_worker_that_writes_a_file_fails_the_job()
    {
        using var factory = new CapatazFactory();
        factory.Settings["Capataz:Workers:fake-a:AnswersInPlace"] = "true";
        factory.Settings["Capataz:ReuseQuestionWorktree"] = "false";
        var client = factory.CreateClient();
        using var repo = await TempGitRepo.CreateAsync();

        var created = await client.CreateJobAsync(new
        {
            repoPath = repo.Path, prompt = "Why?", question = true, allowedWorkers = new[] { "fake-a" }, effort = "low",
        });
        await client.ReadJobEventsAsync(created.Id);
        var job = await client.GetJobAsync(created.Id);

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal(DirectAnswerer.RepoChangedReason, job.Reason);
        Assert.True(File.Exists(Path.Combine(repo.Path, "a.txt")));
    }

    [Fact]
    public async Task A_base_other_than_the_checkout_takes_the_usual_path()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await GitAsync(repo, "commit", "-q", "--allow-empty", "-m", "later");

        var (job, frames) = await AskAsync(repo.Path, "fake-noop", repo.InitialCommit);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Single(job.Subtasks);
        Assert.Contains(frames, f => f.Event == JobEventTypes.PlanCreated);
    }

    [Fact]
    public async Task A_worker_that_does_not_answer_in_place_takes_the_usual_path()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var (job, _) = await AskAsync(repo.Path, "fake-b");

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Single(job.Subtasks);
        Assert.False(File.Exists(Path.Combine(repo.Path, "b.txt")));
    }

    /// <summary>Answers a question and writes its text as a codex exec message.</summary>
    private sealed class TalkingWorker : IWorker
    {
        public string Name => "fake-talk";

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            await onProgress(new OutputLine(OutputStream.StdOut,
                """{"type":"item.completed","item":{"type":"agent_message","text":"It is a readme."}}"""));
            return new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), "It is a readme.", false, false, TimeSpan.Zero);
        }
    }

    [Fact]
    public async Task A_direct_answer_publishes_its_text_as_answer_deltas()
    {
        using var factory = new CapatazFactory();
        factory.Settings["Capataz:Workers:fake-talk:AnswersInPlace"] = "true";
        using var talking = factory.WithWebHostBuilder(b =>
            b.ConfigureServices(s => s.AddSingleton<IWorker>(new TalkingWorker())));
        var client = talking.CreateClient();
        using var subscription = talking.Services.GetRequiredService<TaskEventHub>().SubscribeAll();
        using var repo = await TempGitRepo.CreateAsync();

        var created = await client.CreateJobAsync(new
        {
            repoPath = repo.Path, prompt = "What is in the readme?", question = true,
            allowedWorkers = new[] { "fake-talk" }, effort = "low",
        });
        var job = await client.WaitForJobTerminalAsync(created.Id);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        var deltas = new List<StreamEvent>();
        while (subscription.Reader.TryRead(out var e))
            if (e.Type == EventTypes.AnswerDelta && e.JobId == created.Id)
                deltas.Add(e);
        var delta = Assert.Single(deltas);
        Assert.False(delta.Durable);
        Assert.Equal("It is a readme.", delta.Data.GetProperty("text").GetString());
    }

    [Fact]
    public async Task Turned_off_a_question_takes_the_usual_path()
    {
        using var factory = new CapatazFactory();
        factory.Settings["Capataz:Workers:fake-noop:AnswersInPlace"] = "true";
        factory.Settings["Capataz:DirectAnswer"] = "false";
        var client = factory.CreateClient();
        using var repo = await TempGitRepo.CreateAsync();

        var created = await client.CreateJobAsync(new
        {
            repoPath = repo.Path, prompt = "Why?", question = true, allowedWorkers = new[] { "fake-noop" }, effort = "low",
        });
        var job = await client.WaitForJobTerminalAsync(created.Id);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Single(job.Subtasks);
    }
}
