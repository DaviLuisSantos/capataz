using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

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
        Assert.True(created.SkipPlan);
        Assert.False(created.EscalateOnFailure);
        Assert.Null(created.TestCommand);
        Assert.Null(created.BuildCommand);

        var frames = await _client.ReadJobEventsAsync(created.Id);
        var job = await _client.GetJobAsync(created.Id);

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

        var (asked, question) = await AskAsync("What did that add?", first.Id);
        Assert.Equal(first.RepoPath, asked.RepoPath);
        Assert.Equal(first.IntegrationBranch, asked.BaseRef);
        Assert.Equal(first.IntegrationCommit, asked.BaseCommit);
        Assert.Null(asked.TestCommand);
        Assert.Null(asked.BuildCommand);
        Assert.Equal(JobStatus.Completed, question.Status);
        Assert.Contains("already applied on this base: Add the first file", Assert.Single(question.Plan!.Subtasks).Description);

        var (askedAgain, again) = await AskAsync("Are you sure?", question.Id);
        Assert.Equal(first.IntegrationBranch, askedAgain.BaseRef);
        Assert.Equal(first.IntegrationCommit, askedAgain.BaseCommit);
        Assert.Equal(JobStatus.Completed, again.Status);
        var description = Assert.Single(again.Plan!.Subtasks).Description;
        Assert.Contains("This continues an earlier question: What did that add?", description);
        Assert.Contains("Nothing to do.", description);

        var (changed, second) = await RunAsync(new
        {
            prompt = "Now add the second file",
            continuesFrom = again.Id,
            testCommand = PassingBuild,
            allowedWorkers = new[] { "fake-b" },
            skipPlan = true,
        });
        Assert.False(changed.Question);
        Assert.Equal(first.IntegrationBranch, changed.BaseRef);
        Assert.Equal(first.IntegrationCommit, changed.BaseCommit);
        Assert.Equal(PassingBuild, changed.TestCommand);
        Assert.Null(changed.BuildCommand);
        Assert.Equal(JobStatus.Completed, second.Status);
        var diff = await _client.GetJobDiffAsync(second.Id);
        Assert.Contains("b.txt", diff);
        Assert.DoesNotContain("a.txt", diff);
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

        var (changed, job) = await RunAsync(new
        {
            prompt = "Add it",
            continuesFrom = question.Id,
            testCommand = PassingBuild,
            buildCommand = PassingBuild,
            allowedWorkers = new[] { "fake-a" },
            skipPlan = true,
        });
        Assert.Equal(question.RepoPath, changed.RepoPath);
        Assert.Equal("HEAD", changed.BaseRef);
        Assert.Equal(head, changed.BaseCommit);
        Assert.Equal(PassingBuild, changed.TestCommand);
        Assert.Equal(PassingBuild, changed.BuildCommand);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.NotNull(job.IntegrationBranch);
        var description = Assert.Single(job.Plan!.Subtasks).Description;
        Assert.Contains("This continues an earlier question: What is missing?", description);
        Assert.Contains("Nothing to do.", description);
        Assert.DoesNotContain("already applied", description);

        var (pinned, _) = await RunAsync(new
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

    [Fact]
    public async Task A_continuation_carries_at_most_4000_characters_of_the_previous_answer()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync();
        var (questionId, _) = await harness.CreateJobAsync(repo, prompt: "Explain", configure: j => j with { Question = true, SkipPlan = true });
        await harness.Store.AppendAsync("question-task", EventTypes.WorkerFinished,
            new WorkerFinished(0, null, 1, false, false, new string('~', 5000), null, false), new EventScope(questionId, "main"));
        await harness.Store.AppendAsync(questionId, JobEventTypes.JobCompleted,
            new JobCompleted(false, ["main"], [], null, null), new EventScope(questionId, null));
        var (jobId, job) = await harness.CreateJobAsync(repo, configure: j => j with { SkipPlan = true, ContinuesFrom = questionId });

        await harness.CreateJobRunner(new FakeLead()).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var state = JobProjection.Fold(await harness.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);
        var description = Assert.Single(state.Plan!.Subtasks).Description;
        Assert.Contains("This continues an earlier question: Explain", description);
        Assert.Equal(4000, description.Count(c => c == '~'));
    }
}
