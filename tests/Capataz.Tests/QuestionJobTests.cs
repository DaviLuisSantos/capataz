using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>Question jobs: they answer without changing, integrating, verifying, repairing or escalating anything.</summary>
public class QuestionJobTests : IClassFixture<QuestionJobTests.Host>
{
    public sealed class Host : IDisposable
    {
        public CapatazFactory Factory { get; } = new();
        public HttpClient Client { get; }
        public Host() => Client = Factory.CreateClient();
        public void Dispose() => Factory.Dispose();
    }

    private const string PassingBuild = "git cat-file -e HEAD:README.md";

    private readonly CapatazFactory _factory;
    private readonly HttpClient _client;

    public QuestionJobTests(Host host)
    {
        _factory = host.Factory;
        _client = host.Client;
        _factory.Lead.Reset();
        _factory.ResetWorkers();
    }

    // Every request names a fake worker: the default of a question is the real, paid "dsh".
    private async Task<(JobState Created, JobState Finished)> RunAsync(object body)
    {
        var created = await _client.CreateJobAsync(body);
        await _client.ReadJobEventsAsync(created.Id);
        return (created, await _client.GetJobAsync(created.Id));
    }

    private Task<(JobState Created, JobState Finished)> ChangeAsync(string repo, string prompt) =>
        RunAsync(new
        {
            repoPath = repo,
            prompt,
            testCommand = PassingBuild,
            buildCommand = PassingBuild,
            allowedWorkers = new[] { "fake-a" },
            skipPlan = true,
        });

    private Task<(JobState Created, JobState Finished)> AskAsync(string prompt, string continuesFrom) =>
        RunAsync(new { prompt, continuesFrom, question = true, allowedWorkers = new[] { "fake-noop" } });

    private static async Task<string> GitAsync(TempGitRepo repo, params string[] args) =>
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", .. args]);

    /// <summary>The prompt handed to the worker of a no-plan job.</summary>
    private async Task<string> WorkerPromptAsync(string jobId) =>
        (await _factory.Services.GetRequiredService<IEventStore>().ReadJobAsync(jobId))
            .Single(e => e.Type == EventTypes.TaskCreated).GetPayload<TaskCreated>().Prompt;

    [Fact]
    public async Task A_question_is_answered_without_branches_integration_or_verification()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var created = await _client.CreateJobAsync(new
        {
            repoPath = repo.Path,
            prompt = "What is in the readme?",
            question = true,
            testCommand = PassingBuild,
            buildCommand = PassingBuild,
            allowedWorkers = new[] { "fake-a" },
            escalateOnFailure = true,
            skipPlan = false,
        });
        Assert.True(created.Question);

        var frames = await _client.ReadJobEventsAsync(created.Id);
        var job = await _client.GetJobAsync(created.Id);

        // What a question forces is settled by job.created, after the 202 answer.
        Assert.True(job.Question);
        Assert.True(job.SkipPlan);
        Assert.False(job.EscalateOnFailure);
        Assert.Null(job.TestCommand);
        Assert.Null(job.BuildCommand);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal("Wrote a.txt.", job.Answer);
        Assert.False(job.Unverified);
        Assert.Null(job.IntegrationBranch);
        Assert.Null(job.IntegrationCommit);
        Assert.Null(job.SuggestedMergeCommand);
        var subtask = Assert.Single(job.Subtasks);
        Assert.Equal(SubtaskStatus.Succeeded, subtask.Status);
        Assert.Null(subtask.Commit);
        Assert.Equal(0, _factory.Lead.Calls);

        string[] forbidden =
        [
            EventTypes.ChangesCommitted, EventTypes.VerifyStarted, JobEventTypes.JobVerifyStarted,
            JobEventTypes.IntegrationMerged, JobEventTypes.RepairStarted, JobEventTypes.JobEscalated,
        ];
        Assert.DoesNotContain(frames, f => forbidden.Contains(f.Event));
        Assert.Equal("", (await GitAsync(repo, "branch", "--list", "capataz/*")).Trim());
        Assert.Equal(repo.InitialCommit, (await GitAsync(repo, "rev-parse", "HEAD")).Trim());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_question_ends_with_an_answer_on_both_paths_and_never_verifies_or_repairs(bool answersInPlace)
    {
        using var factory = new CapatazFactory();
        // With AnswersInPlace the DirectAnswerer takes it; without it the question runs as a read-only subtask.
        factory.Settings["Capataz:Workers:fake-noop:AnswersInPlace"] = answersInPlace ? "true" : "false";
        var client = factory.CreateClient();
        using var repo = await TempGitRepo.CreateAsync();
        const string FailingCommand = "git cat-file -e HEAD:missing-file.txt";

        var created = await client.CreateJobAsync(new
        {
            repoPath = repo.Path,
            prompt = "What is in the readme?",
            question = true,
            testCommand = FailingCommand,
            buildCommand = FailingCommand,
            allowedWorkers = new[] { "fake-noop" },
            effort = "low",
        });
        var frames = await client.ReadJobEventsAsync(created.Id);
        var job = await client.GetJobAsync(created.Id);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal("Nothing to do.", job.Answer);
        Assert.Equal(answersInPlace, job.Plan is null);
        Assert.Null(job.IntegrationBranch);
        Assert.False(job.Unverified);
        Assert.Equal(0, factory.Lead.Calls);

        string[] forbidden =
        [
            EventTypes.ChangesCommitted, EventTypes.VerifyStarted, JobEventTypes.JobVerifyStarted,
            JobEventTypes.IntegrationMerged, JobEventTypes.RepairStarted, JobEventTypes.JobEscalated,
        ];
        Assert.DoesNotContain(frames, f => forbidden.Contains(f.Event));
        Assert.Equal("", (await GitAsync(repo, "branch", "--list", "capataz/*")).Trim());
        Assert.Equal(repo.InitialCommit, (await GitAsync(repo, "rev-parse", "HEAD")).Trim());
    }

    [Fact]
    public async Task A_plan_only_question_is_a_400_on_question()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var response = await _client.PostAsJsonAsync("/jobs", new
        {
            repoPath = repo.Path,
            prompt = "Why?",
            question = true,
            planOnly = true,
            allowedWorkers = new[] { "fake-noop" },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("errors").TryGetProperty("question", out _));
        Assert.Equal(0, _factory.Lead.Calls);
    }

    [Fact]
    public async Task Questions_between_two_changes_keep_the_base_of_the_first_change()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var (_, first) = await ChangeAsync(repo.Path, "Add the first file");
        Assert.Equal(JobStatus.Completed, first.Status);

        // The base and the commands are settled by job.created, so they are read from the finished job.
        var (_, question) = await AskAsync("What did that add?", first.Id);
        Assert.Equal(first.RepoPath, question.RepoPath);
        Assert.Equal(first.IntegrationBranch, question.BaseRef);
        Assert.Equal(first.IntegrationCommit, question.BaseCommit);
        Assert.Null(question.TestCommand);
        Assert.Null(question.BuildCommand);
        Assert.Equal(JobStatus.Completed, question.Status);
        Assert.Contains("already applied on this base)\nAdd the first file", await WorkerPromptAsync(question.Id));

        var (_, again) = await AskAsync("Are you sure?", question.Id);
        Assert.Equal(first.IntegrationBranch, again.BaseRef);
        Assert.Equal(first.IntegrationCommit, again.BaseCommit);
        Assert.Equal(JobStatus.Completed, again.Status);
        var prompt = await WorkerPromptAsync(again.Id);
        Assert.Contains("Add the first file", prompt);
        Assert.Contains("### Earlier question\nWhat did that add?", prompt);
        Assert.Contains("Nothing to do.", prompt);

        var (_, second) = await RunAsync(new
        {
            prompt = "Now add the second file",
            continuesFrom = again.Id,
            testCommand = PassingBuild,
            allowedWorkers = new[] { "fake-b" },
            skipPlan = true,
        });
        Assert.False(second.Question);
        Assert.Equal(first.IntegrationBranch, second.BaseRef);
        Assert.Equal(first.IntegrationCommit, second.BaseCommit);
        Assert.Equal(PassingBuild, second.TestCommand);
        Assert.Null(second.BuildCommand);
        Assert.Equal(JobStatus.Completed, second.Status);
        var diff = await _client.GetJobDiffAsync(second.Id);
        Assert.Contains("b.txt", diff);
        // The fake worker writes its prompt, which quotes the earlier answer, so only the changed files are checked.
        Assert.DoesNotContain("diff --git a/a.txt", diff);
    }

    [Fact]
    public async Task Continuing_a_first_question_starts_from_head_or_from_the_requested_base()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var (_, question) = await RunAsync(new
        {
            repoPath = repo.Path,
            prompt = "What is missing?",
            question = true,
            allowedWorkers = new[] { "fake-noop" },
        });
        Assert.Equal(JobStatus.Completed, question.Status);
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "later.txt"), "later\n");
        await GitAsync(repo, "add", "-A");
        await GitAsync(repo, "commit", "-q", "-m", "later");
        var head = (await GitAsync(repo, "rev-parse", "HEAD")).Trim();

        var (_, job) = await RunAsync(new
        {
            prompt = "Add it",
            continuesFrom = question.Id,
            testCommand = PassingBuild,
            buildCommand = PassingBuild,
            allowedWorkers = new[] { "fake-a" },
            skipPlan = true,
        });
        Assert.Equal(question.RepoPath, job.RepoPath);
        Assert.Equal("HEAD", job.BaseRef);
        Assert.Equal(head, job.BaseCommit);
        Assert.Equal(PassingBuild, job.TestCommand);
        Assert.Equal(PassingBuild, job.BuildCommand);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.NotNull(job.IntegrationBranch);
        var prompt = await WorkerPromptAsync(job.Id);
        Assert.Contains("### Earlier question\nWhat is missing?", prompt);
        Assert.Contains("Nothing to do.", prompt);
        Assert.DoesNotContain("already applied", prompt);
        Assert.False(WorkerPrompts.IsReadOnly(prompt));

        var (_, pinned) = await RunAsync(new
        {
            prompt = "And before that?",
            continuesFrom = question.Id,
            baseRef = repo.InitialCommit,
            question = true,
            allowedWorkers = new[] { "fake-noop" },
        });
        Assert.Equal(repo.InitialCommit, pinned.BaseCommit);
    }

    private sealed class RecordingEscalator : IJobEscalator
    {
        public int Calls { get; private set; }

        public Task<string?> EscalateAsync(
            string jobId, JobCreated job, string reason, IReadOnlyList<string> lastOutput, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult<string?>(null);
        }
    }

    [Theory]
    [InlineData("fake-exit", "Nothing to do.")]
    [InlineData("fake-limit", "step limit reached")]
    public async Task A_failed_question_is_neither_repaired_nor_escalated(string worker, string answer)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync(2,
            new FakeWorkerOptions { Name = "fake-exit", MakeChanges = false, ExitCode = 1 },
            new FakeWorkerOptions { Name = "fake-limit", MakeChanges = false, StepLimitHit = true });
        var (jobId, job) = await harness.CreateJobAsync(repo, configure: j => j with
        {
            AllowedWorkers = [worker], Question = true, SkipPlan = true, EscalateOnFailure = true,
        });
        var escalator = new RecordingEscalator();
        var lead = new FakeLead();

        await harness.CreateJobRunner(lead, escalator: escalator).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var events = await harness.Store.ReadJobAsync(jobId);
        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
        Assert.Equal(JobStatus.Failed, state.Status);
        Assert.Equal(answer, state.Answer);
        Assert.Empty(harness.Repair.Calls);
        Assert.Equal(0, escalator.Calls);
        Assert.Equal(0, lead.Calls);
        Assert.DoesNotContain(events, e => e.Type is JobEventTypes.JobEscalated or JobEventTypes.JobVerifyStarted);
        Assert.False(await harness.Worktrees.BranchExistsAsync(repo.Path, JobScheduler.BranchName(jobId, "main")));
    }

    private sealed class FailingRunner : ISubtaskRunner
    {
        public SubtaskRunRequest? Request { get; private set; }

        public Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            Request = request;
            return Task.FromResult(new SubtaskOutcome(request.Subtask.Id, "task", false,
                $"{WorkerFailures.MaxSteps}: step limit reached", null));
        }
    }

    [Fact]
    public async Task The_scheduler_marks_the_request_as_a_question_and_never_repairs_it()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync();
        var (jobId, job) = await harness.CreateJobAsync(repo, configure: j => j with { Question = true, SkipPlan = true });
        var runner = new FailingRunner();
        var plan = new Plan([new Subtask("main", "Ask", "Ask", [], [], "answered", "fake")]);

        var result = await new JobScheduler(runner, harness.Store, harness.Repair)
            .RunAsync(jobId, plan, job, 60, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.True(runner.Request!.Question);
        Assert.Empty(harness.Repair.Calls);
    }
}
