using System.Net.Http.Json;
using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Projects;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>
/// What keeps a thread moving without the user: continuations that stay verified, requests to carry out a plan that go
/// to the lead, and the per-project automatic merge of verified and complete work.
/// </summary>
public class AutoMergeTests : IClassFixture<AutoMergeTests.Host>
{
    public sealed class Host : IDisposable
    {
        public CapatazFactory Factory { get; } = new();
        public HttpClient Client { get; }
        public Host() => Client = Factory.CreateClient();
        public void Dispose() => Factory.Dispose();
    }

    private const string Passing = "git cat-file -e HEAD:README.md";

    private readonly CapatazFactory _factory;
    private readonly HttpClient _client;

    public AutoMergeTests(Host host)
    {
        _factory = host.Factory;
        _client = host.Client;
        _factory.Lead.Reset();
        _factory.ResetWorkers();
    }

    private async Task<JobState> RunAsync(object request)
    {
        var created = await _client.CreateJobAsync(request);
        await _client.ReadJobEventsAsync(created.Id);
        return await _client.GetJobAsync(created.Id);
    }

    private Task<JobState> ChangeAsync(TempGitRepo repo, string worker = "fake-a", string? testCommand = Passing) =>
        RunAsync(new { repoPath = repo.Path, prompt = "Build it", testCommand, allowedWorkers = new[] { worker }, skipPlan = true });

    private async Task EnableAutoMergeAsync(TempGitRepo repo)
    {
        var response = await _client.PutAsJsonAsync("/ui/project", new { path = repo.Path, testCommand = Passing, autoMerge = true });
        response.EnsureSuccessStatusCode();
    }

    private static async Task<string> HeadAsync(TempGitRepo repo) =>
        (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();

    [Fact]
    public async Task A_change_that_continues_a_question_still_gets_the_project_commands()
    {
        using var repo = await TempGitRepo.CreateAsync();
        (await _client.PutAsJsonAsync("/ui/project", new { path = repo.Path, testCommand = Passing, buildCommand = Passing }))
            .EnsureSuccessStatusCode();
        var question = await RunAsync(new { repoPath = repo.Path, prompt = "What is pending?", question = true, allowedWorkers = new[] { "fake-a" } });

        var change = await RunAsync(new { prompt = "Do it", continuesFrom = question.Id, allowedWorkers = new[] { "fake-a" }, skipPlan = true });

        Assert.Equal(Passing, change.TestCommand);
        Assert.Equal(Passing, change.BuildCommand);
        Assert.False(change.Unverified);
    }

    [Fact]
    public async Task Without_the_project_option_nothing_is_merged()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var job = await ChangeAsync(repo);

        Assert.Null(job.AutoMerge);
        Assert.Equal(repo.InitialCommit, await HeadAsync(repo));
    }

    [Fact]
    public async Task A_verified_and_complete_job_is_merged_and_so_is_its_continuation()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await EnableAutoMergeAsync(repo);

        var first = await ChangeAsync(repo);
        var second = await RunAsync(new { prompt = "More", continuesFrom = first.Id, allowedWorkers = new[] { "fake-b" }, skipPlan = true });

        Assert.Equal("merged", first.AutoMerge?.Status);
        Assert.Null(first.SuggestedMergeCommand);
        Assert.Equal("merged", second.AutoMerge?.Status);
        Assert.Equal(second.AutoMerge!.Commit, await HeadAsync(repo));
        Assert.True(File.Exists(Path.Combine(repo.Path, "a.txt")));
        Assert.True(File.Exists(Path.Combine(repo.Path, "b.txt")));
    }

    [Theory]
    [InlineData("fake-partial", Passing)]
    [InlineData("fake-a", null)]
    public async Task Partial_or_untested_work_waits_for_the_user(string worker, string? testCommand)
    {
        using var repo = await TempGitRepo.CreateAsync();
        // The option is on and the project itself has no test command, so a request without one stays unverified.
        (await _client.PutAsJsonAsync("/ui/project", new { path = repo.Path, autoMerge = true })).EnsureSuccessStatusCode();

        var job = await ChangeAsync(repo, worker, testCommand);

        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal("skipped", job.AutoMerge?.Status);
        Assert.Equal(repo.InitialCommit, await HeadAsync(repo));
    }

    [Fact]
    public async Task A_complete_continuation_of_unmerged_work_is_not_merged()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await EnableAutoMergeAsync(repo);
        var partial = await ChangeAsync(repo, "fake-partial");

        var next = await RunAsync(new { prompt = "Rest", continuesFrom = partial.Id, allowedWorkers = new[] { "fake-a" }, skipPlan = true });

        Assert.Equal("skipped", next.AutoMerge?.Status);
        Assert.Equal(repo.InitialCommit, await HeadAsync(repo));
    }

    [Fact]
    public async Task Saving_commands_without_the_option_keeps_it()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await EnableAutoMergeAsync(repo);

        var response = await _client.PutAsJsonAsync("/ui/project", new { path = repo.Path, testCommand = Passing });
        var info = await response.Content.ReadFromJsonAsync<ProjectInfo>(CapatazJson.Options);

        Assert.True(info!.AutoMerge);
    }

    [Theory]
    [InlineData("Agora execute o plano", "Plan the native AOT work", true)]
    [InlineData("Implemente o plano acima", "Any earlier request", true)]
    [InlineData("Pode executar", "Planege a integração do native AOT", true)]
    [InlineData("Pode executar", "Quais são as pendências?", false)]
    [InlineData("Planeje a integração", "Any earlier request", false)]
    [InlineData("Corrija o texto do botão", "Planeje a tela", false)]
    public void A_request_to_carry_out_a_plan_is_recognised(string prompt, string previous, bool expected) =>
        Assert.Equal(expected, PlanExecutionRequest.Matches(prompt, previous));

    [Fact]
    public async Task Carrying_out_a_plan_goes_to_the_lead_even_without_asking_for_one()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var first = await ChangeAsync(repo);

        var next = await RunAsync(new { prompt = "Agora execute o plano", continuesFrom = first.Id });

        Assert.False(next.SkipPlan);
        Assert.True(next.ExecutesPlan);
    }

    [Fact]
    public void A_worker_that_has_the_whole_request_is_not_told_it_has_one_part()
    {
        var subtask = new Subtask("main", "Do it", "Do it", [], [], "Done.", "fake-a", true);
        var request = new SubtaskRunRequest("job", subtask, "repo", "Do it", "HEAD", "abc", "branch", [], null, 60, WholeJob: true);

        var whole = SubtaskPrompt.Build(request);
        var part = SubtaskPrompt.Build(request with { WholeJob = false });

        Assert.DoesNotContain("Other subtasks are handled separately", whole);
        Assert.Contains("Other subtasks are handled separately", part);
        foreach (var prompt in new[] { whole, part })
            Assert.Contains("never makes the status partial", prompt);
    }
}
