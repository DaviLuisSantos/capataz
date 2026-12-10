using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>Jobs created with skipPlan: one synthetic subtask, no lead call, normal repair/integration/verification.</summary>
public class SkipPlanTests : IClassFixture<SkipPlanTests.Host>
{
    public sealed class Host : IDisposable
    {
        public CapatazFactory Factory { get; } = new();
        public HttpClient Client { get; }
        public Host() => Client = Factory.CreateClient();
        public void Dispose() => Factory.Dispose();
    }

    private const string PassingBuild = "git cat-file -e HEAD:README.md";
    private const string NeedsFixedFile = "git cat-file -e HEAD:fixed.txt";

    private readonly CapatazFactory _factory;
    private readonly HttpClient _client;

    public SkipPlanTests(Host host)
    {
        _factory = host.Factory;
        _client = host.Client;
        _factory.Lead.Reset();
        _factory.ResetWorkers();
        LeadOptions.AutoSkipPlan = false; // the factory's default; tests that need the classifier turn it on
        LeadOptions.ReusePlans = true;
        LeadOptions.PlanSkipSignals = false;
        LeadOptions.KnownProjectMinJobs = 5;
    }

    private JobService Service => _factory.Services.GetRequiredService<JobService>();

    private LeadOptions LeadOptions => _factory.Services.GetRequiredService<IOptions<CapatazOptions>>().Value.Lead;

    private Task<JobState> CreateAsync(string repo, string worker, string testCommand = PassingBuild, string prompt = "Build the thing") =>
        Service.CreateAsync(new CreateJobRequest(repo, prompt, testCommand, PassingBuild, [worker], null, null, null, true));

    private async Task<List<TaskEvent>> JobEventsAsync(string jobId) =>
        (await _factory.Services.GetRequiredService<IEventStore>().ReadJobAsync(jobId)).Where(e => e.TaskId == jobId).ToList();

    [Fact]
    public async Task Skip_plan_job_has_one_synthetic_subtask_and_never_calls_the_lead()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var prompt = "Add the thing\nwith   a second line and a very long description that goes well beyond the eighty character limit";

        var created = await CreateAsync(repo.Path, "fake-a", prompt: prompt);
        Assert.True(created.SkipPlan);
        await _client.ReadJobEventsAsync(created.Id);

        var job = await _client.GetJobAsync(created.Id);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.True(job.SkipPlan);
        Assert.Equal(0, _factory.Lead.Calls);
        Assert.Equal(0m, job.LeadCostUsd);

        var sub = Assert.Single(job.Plan!.Subtasks);
        Assert.Equal("main", sub.Id);
        Assert.Equal(prompt, sub.Description);
        Assert.Equal("fake-a", sub.Worker);
        Assert.Empty(sub.Files);
        Assert.Empty(sub.DependsOn);
        Assert.True(sub.Title.Length <= 80);
        Assert.DoesNotContain('\n', sub.Title);

        var state = Assert.Single(job.Subtasks);
        Assert.Equal(SubtaskStatus.Succeeded, state.Status);
        Assert.Contains("a.txt", state.Files);

        var events = await JobEventsAsync(created.Id);
        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.PlanRequested);
        var plan = Assert.Single(events, e => e.Type == JobEventTypes.PlanCreated).GetPayload<PlanCreated>();
        Assert.Empty(plan.Attempts);
        Assert.Empty(plan.AddedDependencies);

        Assert.NotNull(job.IntegrationBranch);
        Assert.True(await new WorktreeManager(repo.Git).BranchExistsAsync(repo.Path, job.IntegrationBranch!));
    }

    [Fact]
    public async Task Job_without_a_test_command_completes_unverified_without_verification_or_repair()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var created = await Service.CreateAsync(new CreateJobRequest(repo.Path, "Do it", null, null, ["fake-a"], null, null, null, true));
        Assert.Null(created.TestCommand);

        var events = await _client.ReadJobEventsAsync(created.Id);
        var job = await _client.GetJobAsync(created.Id);

        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.True(job.Unverified);
        Assert.NotNull(job.IntegrationBranch);
        Assert.DoesNotContain(events, e => e.Event is JobEventTypes.JobVerifyStarted or JobEventTypes.RepairStarted);
    }

    [Fact]
    public async Task Skip_plan_job_uses_verification_and_the_repair_ladder()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var created = await CreateAsync(repo.Path, "fake-fix", NeedsFixedFile);
        await _client.ReadJobEventsAsync(created.Id);

        var job = await _client.GetJobAsync(created.Id);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal(0, _factory.Lead.Calls);
        var events = await JobEventsAsync(created.Id);
        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.PlanRequested);
        Assert.Contains(events, e => e.Type == JobEventTypes.JobVerifyFinished);
        Assert.True(Assert.Single(events, e => e.Type == JobEventTypes.RepairFinished).GetPayload<RepairFinished>().Succeeded);
        Assert.Contains("fixed.txt", await _client.GetJobDiffAsync(created.Id));
    }

    [Fact]
    public async Task Skip_plan_job_with_unrepairable_tests_fails_needing_a_human()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var created = await CreateAsync(repo.Path, "fake-stubborn", NeedsFixedFile);
        await _client.ReadJobEventsAsync(created.Id);

        var job = await _client.GetJobAsync(created.Id);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal("needs_human", job.FailureKind);
        Assert.Equal(0, _factory.Lead.Calls);
    }

    private static Plan PlanWith(string worker) =>
        new([new Subtask("A", "Title A", "Do A", ["a.txt"], [], "a exists", worker)], "A plan");

    [Fact]
    public async Task A_failed_no_plan_job_with_escalation_is_retried_as_a_planned_job_linked_to_it()
    {
        using var repo = await TempGitRepo.CreateAsync();
        _factory.Lead.Enqueue(PlanWith("fake-a"));

        // fake-silent (the first worker) changes nothing and gives no answer, so the no-plan job fails.
        var created = await Service.CreateAsync(new CreateJobRequest(
            repo.Path, "Build the thing", PassingBuild, PassingBuild, ["fake-silent", "fake-a"], null, null, null, true, true));
        Assert.True(created.EscalateOnFailure);
        var frames = await _client.ReadJobEventsAsync(created.Id);

        var failed = await _client.GetJobAsync(created.Id);
        Assert.Equal(JobStatus.Failed, failed.Status);
        var next = Assert.IsType<string>(failed.EscalatedTo);
        var types = frames.DurableTypes().ToList();
        Assert.True(types.IndexOf(JobEventTypes.JobEscalated) is > 0 && types.IndexOf(JobEventTypes.JobEscalated) < types.IndexOf(JobEventTypes.JobFailed));

        var retried = await _client.WaitForJobTerminalAsync(next);
        Assert.Equal(JobStatus.Completed, retried.Status);
        Assert.False(retried.SkipPlan);
        Assert.False(retried.EscalateOnFailure);
        Assert.Equal(created.Id, retried.EscalatedFrom);
        Assert.Null(retried.EscalatedTo);
        Assert.Equal(failed.AllowedWorkers, retried.AllowedWorkers);

        var request = Assert.Single(_factory.Lead.Requests);
        Assert.Contains("subtask main failed", request.PriorFailure);
        Assert.NotNull(request.RepoMap);
    }

    [Theory]
    [InlineData(false)] // explicitly off
    [InlineData(null)]  // not said: only an automatically skipped job escalates, and this one was skipped explicitly
    public async Task A_failed_no_plan_job_without_escalation_is_not_retried(bool? escalateOnFailure)
    {
        using var repo = await TempGitRepo.CreateAsync();

        var created = await Service.CreateAsync(new CreateJobRequest(
            repo.Path, "Build the thing", PassingBuild, PassingBuild, ["fake-silent", "fake-a"], null, null, null, true, escalateOnFailure));
        var frames = await _client.ReadJobEventsAsync(created.Id);

        var failed = await _client.GetJobAsync(created.Id);
        Assert.Equal(JobStatus.Failed, failed.Status);
        Assert.Null(failed.EscalatedTo);
        Assert.DoesNotContain(frames, f => f.Event == JobEventTypes.JobEscalated);
        Assert.Equal(0, _factory.Lead.Calls);
    }

    [Fact]
    public async Task The_classifier_skips_the_plan_of_a_small_request_and_turns_escalation_on()
    {
        using var repo = await TempGitRepo.CreateAsync();
        LeadOptions.AutoSkipPlan = true;

        var created = await Service.CreateAsync(new CreateJobRequest(
            repo.Path, "Add a comment to README.md", PassingBuild, PassingBuild, ["fake-a"], null, null));
        await _client.ReadJobEventsAsync(created.Id);

        Assert.True(created.SkipPlan);
        Assert.True(created.EscalateOnFailure);
        Assert.Equal(JobStatus.Completed, (await _client.GetJobAsync(created.Id)).Status);
        Assert.Equal(0, _factory.Lead.Calls);
    }

    [Fact]
    public async Task With_the_plan_skip_signals_a_small_request_skips_the_plan_only_in_a_known_project_without_a_new_dependency()
    {
        using var repo = await TempGitRepo.CreateAsync();
        LeadOptions.AutoSkipPlan = true;
        LeadOptions.PlanSkipSignals = true;
        LeadOptions.KnownProjectMinJobs = 1;
        _factory.Lead.Enqueue(PlanWith("fake-a")).Enqueue(PlanWith("fake-a"));

        Task<JobState> Create(string prompt) =>
            Service.CreateAsync(new CreateJobRequest(repo.Path, prompt, PassingBuild, PassingBuild, ["fake-a"], null, null));

        // No approved job in this repository yet: the lead plans it, and its approval makes the repository known.
        var unknown = await Create("Add a comment to README.md");
        await _client.ReadJobEventsAsync(unknown.Id);
        Assert.False(unknown.SkipPlan);
        Assert.Equal(JobStatus.Completed, (await _client.GetJobAsync(unknown.Id)).Status);

        var known = await Create("Add a note to README.md");
        await _client.ReadJobEventsAsync(known.Id);
        Assert.True(known.SkipPlan);
        Assert.True(known.EscalateOnFailure);

        var dependency = await Create("Run npm install left-pad");
        await _client.ReadJobEventsAsync(dependency.Id);
        Assert.False(dependency.SkipPlan);
        Assert.Equal(2, _factory.Lead.Calls);
    }

    [Fact]
    public async Task The_classifier_never_overrides_an_explicit_choice_or_a_plan_only_job()
    {
        using var repo = await TempGitRepo.CreateAsync();
        LeadOptions.AutoSkipPlan = true;
        // The two jobs are the same request: without this the second one would reuse the first one's plan.
        LeadOptions.ReusePlans = false;
        _factory.Lead.Enqueue(PlanWith("fake-a")).Enqueue(PlanWith("fake-a"));

        var explicitPlan = await Service.CreateAsync(new CreateJobRequest(
            repo.Path, "Add a comment to README.md", null, null, ["fake-a"], null, true, null, false));
        var planOnly = await Service.CreateAsync(new CreateJobRequest(
            repo.Path, "Add a comment to README.md", null, null, ["fake-a"], null, true));
        await _client.ReadJobEventsAsync(explicitPlan.Id);
        await _client.ReadJobEventsAsync(planOnly.Id);

        Assert.False(explicitPlan.SkipPlan);
        Assert.False(explicitPlan.EscalateOnFailure);
        Assert.False(planOnly.SkipPlan);
        Assert.Equal(2, _factory.Lead.Calls);
    }

    [Theory]
    [InlineData(false, "Add a comment to README.md")] // classifier off
    [InlineData(true, "Add a comment to README.md and then refactor the whole project")] // a broad request
    public async Task Requests_the_classifier_does_not_skip_go_through_the_lead(bool autoSkipPlan, string prompt)
    {
        using var repo = await TempGitRepo.CreateAsync();
        LeadOptions.AutoSkipPlan = autoSkipPlan;
        _factory.Lead.Enqueue(PlanWith("fake-a"));

        var created = await Service.CreateAsync(new CreateJobRequest(repo.Path, prompt, PassingBuild, PassingBuild, ["fake-a"], null, null));
        await _client.ReadJobEventsAsync(created.Id);

        Assert.False(created.SkipPlan);
        Assert.False(created.EscalateOnFailure);
        Assert.Equal(1, _factory.Lead.Calls);
        Assert.Equal(JobStatus.Completed, (await _client.GetJobAsync(created.Id)).Status);
    }

    [Fact]
    public async Task Discard_deletes_the_job_branches_and_keeps_the_users_branch()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var created = await CreateAsync(repo.Path, "fake-a");
        await _client.ReadJobEventsAsync(created.Id);
        var job = await _client.GetJobAsync(created.Id);
        var git = new WorktreeManager(repo.Git);
        var subtaskBranch = JobScheduler.BranchName(created.Id, "main");
        Assert.True(await git.BranchExistsAsync(repo.Path, job.IntegrationBranch!));
        Assert.True(await git.BranchExistsAsync(repo.Path, subtaskBranch));

        var result = await Service.DiscardAsync(created.Id);

        Assert.Equal(JobDiscardStatus.Ok, result.Status);
        Assert.Contains(job.IntegrationBranch!, result.Deleted);
        Assert.Contains(subtaskBranch, result.Deleted);
        Assert.False(await git.BranchExistsAsync(repo.Path, job.IntegrationBranch!));
        Assert.False(await git.BranchExistsAsync(repo.Path, subtaskBranch));
        Assert.Equal(repo.InitialCommit, await git.ResolveCommitAsync(repo.Path, "refs/heads/main"));

        // Discarding again deletes nothing and does not fail.
        var again = await Service.DiscardAsync(created.Id);
        Assert.Equal(JobDiscardStatus.Ok, again.Status);
        Assert.Empty(again.Deleted);
    }

    [Fact]
    public async Task Discard_refuses_a_running_job_and_an_unknown_job()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var created = await CreateAsync(repo.Path, "fake-slow");

        Assert.Equal(JobDiscardStatus.NotFinished, (await Service.DiscardAsync(created.Id)).Status);
        Assert.Equal(JobDiscardStatus.NotFound, (await Service.DiscardAsync("0123456789abcdef0123456789abcdef")).Status);

        await Service.CancelAsync(created.Id);
        await _client.WaitForJobTerminalAsync(created.Id);
    }
}
