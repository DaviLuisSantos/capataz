using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging;

namespace Capataz.Tests;

/// <summary>The prompt of a question job: how to work, the repository map and the read-only suffix.</summary>
public class QuestionPromptTests
{
    private const string HowToWork = "## How to work";
    private const string MapSection = "## Repository map";

    private static SubtaskRunRequest Request(string? repoMap) => new(
        "job", new Subtask("main", "Ask", "Ask", [], [], "answered", "fake"), "repo", "Why?", "HEAD", "abc", "branch",
        [], null, 60, Question: true, RepoMap: repoMap);

    [Fact]
    public void A_question_prompt_says_how_to_work_and_ends_with_the_read_only_instruction()
    {
        var prompt = SubtaskPrompt.Build(Request(null));

        Assert.Contains("read, grep, glob", prompt);
        Assert.Contains("shell only for what they cannot do", prompt);
        Assert.Contains("independent tools together in the same step", prompt);
        Assert.DoesNotContain(MapSection, prompt);
        Assert.DoesNotContain("repository map", prompt);
        Assert.True(prompt.IndexOf("## Answer format", StringComparison.Ordinal) < prompt.IndexOf(HowToWork, StringComparison.Ordinal));
        Assert.EndsWith(WorkerPrompts.ReadOnly, prompt);
    }

    [Fact]
    public void Only_a_question_prompt_asks_to_stay_focused()
    {
        const string note = "Stay focused on the question and avoid excessive or redundant tool calls. Answer as soon as you have enough evidence.";

        Assert.Contains(note, SubtaskPrompt.Build(Request(null)));
        Assert.DoesNotContain("Stay focused", SubtaskPrompt.Build(Request(null) with { Question = false }));
    }

    [Fact]
    public void A_question_prompt_carries_the_repository_map_before_the_read_only_instruction()
    {
        var prompt = SubtaskPrompt.Build(Request(".: README.md\nsrc: A.cs"));

        Assert.Contains("do not list folders it already shows", prompt);
        Assert.Contains("src: A.cs", prompt);
        Assert.True(prompt.IndexOf(HowToWork, StringComparison.Ordinal) < prompt.IndexOf(MapSection, StringComparison.Ordinal));
        Assert.EndsWith(WorkerPrompts.ReadOnly, prompt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Slow")]
    public async Task A_question_job_puts_the_map_in_the_task_prompt_only_when_it_is_on(bool enabled)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync();
        harness.Options.Lead.RepoMap = enabled;
        var (jobId, job) = await harness.CreateJobAsync(repo, configure: j => j with
        {
            AllowedWorkers = ["fake-noop"], Question = true, SkipPlan = true,
        });

        await harness.CreateJobRunner(new FakeLead()).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var created = Assert.Single(await harness.SubtaskEventsAsync(jobId, "main"), e => e.Type == EventTypes.TaskCreated);
        var prompt = created.GetPayload<TaskCreated>().Prompt;
        Assert.Equal(enabled, prompt.Contains(MapSection, StringComparison.Ordinal));
        Assert.Equal(enabled, prompt.Contains("README.md", StringComparison.Ordinal));
        Assert.EndsWith(WorkerPrompts.ReadOnly, prompt);
    }

    [Fact]
    public async Task A_question_job_logs_no_warning_about_its_missing_branch()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync();
        var (jobId, job) = await harness.CreateJobAsync(repo, configure: j => j with
        {
            AllowedWorkers = ["fake-noop"], Question = true, SkipPlan = true,
        });
        var logger = new WarningLogger();
        var options = Microsoft.Extensions.Options.Options.Create(harness.Options);
        var runner = Build.JobRunner(
            new FakeLead(), harness.Scheduler, harness.Store, options, logger,
            new JobIntegrator(harness.Worktrees, harness.Paths, harness.Store),
            new JobVerifier(new Verifier(harness.Worktrees), harness.Worktrees, harness.Store, options, harness.Paths),
            harness.Repair, harness.Worktrees, harness.Paths);

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var state = JobProjection.Fold(await harness.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);
        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.False(await harness.Worktrees.BranchExistsAsync(repo.Path, JobScheduler.BranchName(jobId, "main")));
        Assert.Empty(logger.Warnings);
    }

    private sealed class WarningLogger : ILogger<JobRunner>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }
}
