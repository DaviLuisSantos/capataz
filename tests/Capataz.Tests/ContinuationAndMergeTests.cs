using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Api;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>Continuing a finished job from its integration branch, and merging that branch into the user's branch on request.</summary>
public class ContinuationAndMergeTests : IClassFixture<ContinuationAndMergeTests.Host>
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

    public ContinuationAndMergeTests(Host host)
    {
        _factory = host.Factory;
        _client = host.Client;
        _factory.Lead.Reset();
        _factory.ResetWorkers();
    }

    private async Task<JobState> RunJobAsync(string repo, string worker, string prompt = "Build the thing")
    {
        var created = await _client.CreateJobAsync(new
        {
            repoPath = repo,
            prompt,
            testCommand = PassingBuild,
            buildCommand = PassingBuild,
            allowedWorkers = new[] { worker },
            skipPlan = true,
        });
        await _client.ReadJobEventsAsync(created.Id);
        return await _client.GetJobAsync(created.Id);
    }

    private static async Task<string> GitAsync(TempGitRepo repo, params string[] args) =>
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", .. args]);

    private async Task<(HttpStatusCode Status, MergeResponse Body)> MergeAsync(string jobId)
    {
        var response = await _client.PostAsync($"/jobs/{jobId}/merge", null);
        return (response.StatusCode, (await response.Content.ReadFromJsonAsync<MergeResponse>(CapatazJson.Options))!);
    }

    [Fact]
    public async Task A_continuation_starts_from_the_integration_commit_and_inherits_the_commands()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var first = await RunJobAsync(repo.Path, "fake-a", "Add the first file");
        Assert.Equal(JobStatus.Completed, first.Status);
        Assert.NotNull(first.IntegrationCommit);

        var created = await _client.CreateJobAsync(new
        {
            prompt = "Now add the second file",
            continuesFrom = first.Id,
            allowedWorkers = new[] { "fake-b" },
            skipPlan = true,
        });
        // POST /jobs answers while the job prepares: what it inherits is settled by job.created, so it is read from the job.
        Assert.Equal(first.Id, created.ContinuesFrom);
        Assert.Equal("Now add the second file", created.Prompt);

        await _client.ReadJobEventsAsync(created.Id);
        var job = await _client.GetJobAsync(created.Id);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal(first.Id, job.ContinuesFrom);
        Assert.Equal(first.RepoPath, job.RepoPath);
        Assert.Equal(first.IntegrationBranch, job.BaseRef);
        Assert.Equal(first.IntegrationCommit, job.BaseCommit);
        Assert.Equal(PassingBuild, job.TestCommand);
        Assert.Equal(PassingBuild, job.BuildCommand);
        Assert.Equal("Now add the second file", job.Prompt);

        Assert.Equal("Now add the second file", Assert.Single(job.Plan!.Subtasks).Description);
        var prompt = (await _factory.Services.GetRequiredService<IEventStore>().ReadJobAsync(job.Id))
            .Single(e => e.Type == EventTypes.TaskCreated).GetPayload<TaskCreated>().Prompt;
        Assert.Contains("already applied on this base)\nAdd the first file", prompt);
        Assert.Contains("Wrote a.txt.", prompt);

        // The new job only adds what it did itself; the first job's file is already part of its base.
        var diff = await _client.GetJobDiffAsync(job.Id);
        Assert.Contains("b.txt", diff);
        // The fake worker writes its prompt, which quotes the earlier answer, so only the changed files are checked.
        Assert.DoesNotContain("diff --git a/a.txt", diff);
    }

    [Fact]
    public async Task A_continuation_without_workers_inherits_the_workers_of_the_earlier_job()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var first = await RunJobAsync(repo.Path, "fake-a");

        var created = await _client.CreateJobAsync(new { prompt = "Again", continuesFrom = first.Id, skipPlan = true });
        await _client.ReadJobEventsAsync(created.Id);

        // Inherited while the job prepares, so it shows in the job after job.created, not in the 202 answer.
        Assert.Equal(new[] { "fake-a" }, (await _client.GetJobAsync(created.Id)).AllowedWorkers);
    }

    [Fact]
    public async Task Continuing_a_job_that_does_not_exist_is_a_400_on_continuesFrom()
    {
        var response = await _client.PostAsJsonAsync("/jobs", new { prompt = "Go on", continuesFrom = "no-such-job" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("errors").TryGetProperty("continuesFrom", out _));
        Assert.False(body.GetProperty("errors").TryGetProperty("repoPath", out _));
    }

    [Fact]
    public async Task Merge_into_a_clean_repo_creates_a_merge_commit_on_the_current_branch()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var job = await RunJobAsync(repo.Path, "fake-a");

        var (status, body) = await MergeAsync(job.Id);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(MergeStatuses.Merged, body.Status);
        Assert.Equal(job.IntegrationBranch, body.Branch);
        var head = (await GitAsync(repo, "rev-parse", "HEAD")).Trim();
        Assert.Equal(head, body.Commit);
        // --no-ff: a merge commit has two parents, and the user's branch has the file.
        Assert.Equal(3, (await GitAsync(repo, "rev-list", "--parents", "-n", "1", "HEAD")).Trim().Split(' ').Length);
        Assert.True(File.Exists(Path.Combine(repo.Path, "a.txt")));
        Assert.Equal("main", (await GitAsync(repo, "branch", "--show-current")).Trim());

        // The merge is recorded on the job: the fold shows it merged, by whom and with which commit.
        Assert.True((await _client.GetJobAsync(job.Id)).Merged);
        var merged = Assert.Single((await _factory.Services.GetRequiredService<IEventStore>().ReadJobAsync(job.Id))
            .Where(e => e.Type == JobEventTypes.JobMerged)).GetPayload<JobMerged>();
        Assert.Equal(head, merged.Commit);
        Assert.Equal("ui", merged.Source);
    }

    [Fact]
    public async Task Discard_deletes_the_branches_and_is_recorded_on_the_job()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var job = await RunJobAsync(repo.Path, "fake-a");
        Assert.False(job.Discarded);

        var response = await _client.PostAsync($"/jobs/{job.Id}/discard", null);

        Assert.True(response.IsSuccessStatusCode, response.StatusCode.ToString());
        Assert.True((await _client.GetJobAsync(job.Id)).Discarded);
        var discarded = Assert.Single((await _factory.Services.GetRequiredService<IEventStore>().ReadJobAsync(job.Id))
            .Where(e => e.Type == JobEventTypes.JobDiscarded)).GetPayload<JobDiscarded>();
        Assert.Contains(job.IntegrationBranch!, discarded.Deleted);
        Assert.False((await repo.Git.RunAsync(repo.Path, ["rev-parse", "--verify", "--quiet", $"refs/heads/{job.IntegrationBranch}"])).Success);
    }

    [Fact]
    public async Task Merge_with_uncommitted_changes_reports_dirty_and_touches_nothing()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var job = await RunJobAsync(repo.Path, "fake-a");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "README.md"), "# edited\n");
        var headBefore = (await GitAsync(repo, "rev-parse", "HEAD")).Trim();

        var (status, body) = await MergeAsync(job.Id);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal(MergeStatuses.Dirty, body.Status);
        Assert.Equal(headBefore, (await GitAsync(repo, "rev-parse", "HEAD")).Trim());
        Assert.False(File.Exists(Path.Combine(repo.Path, "a.txt")));
        Assert.Equal("# edited\n", await File.ReadAllTextAsync(Path.Combine(repo.Path, "README.md")));
    }

    private async Task<JobState> RunWithUncommittedAsync(string repo, bool? includeUncommitted)
    {
        var created = await _client.CreateJobAsync(new
        {
            repoPath = repo,
            prompt = "Build the thing",
            testCommand = PassingBuild,
            buildCommand = PassingBuild,
            allowedWorkers = new[] { "fake-a" },
            skipPlan = true,
            includeUncommitted,
        });
        await _client.ReadJobEventsAsync(created.Id);
        return await _client.GetJobAsync(created.Id);
    }

    [Fact]
    public async Task A_job_that_includes_uncommitted_changes_sees_them_and_merges_without_committing_them()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "README.md"), "# edited\n");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "notes.md"), "my notes\n");

        var job = await RunWithUncommittedAsync(repo.Path, includeUncommitted: true);

        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal("# edited", (await GitAsync(repo, "show", $"{job.BaseCommit}:README.md")).TrimEnd('\r', '\n'));
        Assert.Equal("my notes", (await GitAsync(repo, "show", $"{job.BaseCommit}:notes.md")).TrimEnd('\r', '\n'));
        Assert.DoesNotContain("notes.md", await _client.GetJobDiffAsync(job.Id));

        var (status, body) = await MergeAsync(job.Id);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(MergeStatuses.Merged, body.Status);
        Assert.Equal("a.txt", (await GitAsync(repo, "diff", "--name-only", "HEAD^", "HEAD")).Trim());
        Assert.Equal("# edited\n", await File.ReadAllTextAsync(Path.Combine(repo.Path, "README.md")));
        Assert.Equal("my notes\n", await File.ReadAllTextAsync(Path.Combine(repo.Path, "notes.md")));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_job_starts_from_head_without_the_option_or_without_changes(bool? includeUncommitted, bool dirty)
    {
        using var repo = await TempGitRepo.CreateAsync();
        if (dirty)
            await File.WriteAllTextAsync(Path.Combine(repo.Path, "notes.md"), "my notes\n");
        var head = (await GitAsync(repo, "rev-parse", "HEAD")).Trim();

        var job = await RunWithUncommittedAsync(repo.Path, includeUncommitted);

        Assert.Equal(head, job.BaseCommit);
    }

    [Fact]
    public async Task Merge_with_a_conflict_aborts_and_leaves_the_repo_clean()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var job = await RunJobAsync(repo.Path, "fake-a");
        // The user adds their own a.txt on main in the meantime: both sides add the file with different content.
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "a.txt"), "mine\n");
        await GitAsync(repo, "add", "-A");
        await GitAsync(repo, "commit", "-q", "-m", "user a.txt");
        var headBefore = (await GitAsync(repo, "rev-parse", "HEAD")).Trim();

        var (status, body) = await MergeAsync(job.Id);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal(MergeStatuses.Conflict, body.Status);
        Assert.Contains("a.txt", body.Message);
        Assert.Equal(headBefore, (await GitAsync(repo, "rev-parse", "HEAD")).Trim());
        Assert.Equal("", (await GitAsync(repo, "status", "--porcelain")).Trim());
        Assert.False((await repo.Git.RunAsync(repo.Path, ["rev-parse", "-q", "--verify", "MERGE_HEAD"])).Success);
        // git may restore the file with CRLF on Windows (core.autocrlf); only the content matters.
        Assert.Equal("mine", (await File.ReadAllTextAsync(Path.Combine(repo.Path, "a.txt"))).TrimEnd('\r', '\n'));
    }

    [Fact]
    public async Task Merge_on_a_detached_head_is_refused()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var job = await RunJobAsync(repo.Path, "fake-a");
        await GitAsync(repo, "checkout", "-q", "--detach");

        var (status, body) = await MergeAsync(job.Id);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal(MergeStatuses.Detached, body.Status);
        Assert.False(File.Exists(Path.Combine(repo.Path, "a.txt")));
    }

    [Fact]
    public async Task Merge_of_an_unknown_job_is_a_404_and_of_a_job_without_integration_a_409()
    {
        var (status, body) = await MergeAsync("no-such-job");
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal(MergeStatuses.NotFound, body.Status);

        using var repo = await TempGitRepo.CreateAsync();
        var failed = await RunJobAsync(repo.Path, "fake-silent");
        (status, body) = await MergeAsync(failed.Id);
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal(MergeStatuses.NoIntegration, body.Status);
    }
}
