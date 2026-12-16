using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>The folder of a session across its prompts: giving it one, changing it and leaving it.</summary>
public class SessionFolderTests : IClassFixture<SessionFolderTests.Host>
{
    public sealed class Host : IDisposable
    {
        public CapatazFactory Factory { get; } = new();
        public HttpClient Client { get; }

        public Host()
        {
            // The worker that answers the chats, with or without a folder.
            Factory.Settings["Capataz:Workers:fake-noop:AnswersInPlace"] = "true";
            Client = Factory.CreateClient();
        }

        public void Dispose()
        {
            Client.Dispose();
            Factory.Dispose();
        }
    }

    private const string PassingBuild = "git cat-file -e HEAD:README.md";
    private const string Pending = "Esta sessão tem uma entrega que ainda não foi integrada. Faça o merge ou descarte antes de trocar a pasta.";

    private readonly CapatazFactory _factory;
    private readonly HttpClient _client;

    public SessionFolderTests(Host host)
    {
        _factory = host.Factory;
        _client = host.Client;
        _factory.Lead.Reset();
        _factory.ResetWorkers();
    }

    private async Task<JobState> RunJobAsync(object body)
    {
        var created = await _client.CreateJobAsync(body);
        await _client.ReadJobEventsAsync(created.Id);
        return await _client.GetJobAsync(created.Id);
    }

    private async Task<JobState> DeliverAsync(string repo)
    {
        var job = await RunJobAsync(new
        {
            repoPath = repo,
            prompt = "Build the thing",
            testCommand = PassingBuild,
            buildCommand = PassingBuild,
            allowedWorkers = new[] { "fake-a" },
            skipPlan = true,
            chat = false,
        });
        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.NotNull(job.IntegrationBranch);
        return job;
    }

    private async Task<JobState> AskAsync(string from)
    {
        var job = await RunJobAsync(new
        {
            prompt = "What did you do?",
            continuesFrom = from,
            question = true,
            allowedWorkers = new[] { "fake-noop" },
            skipPlan = true,
        });
        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.True(job.Question);
        return job;
    }

    private Task<JobState> ChangeInAsync(string from, string repo, string? baseRef = null) =>
        RunJobAsync(new
        {
            prompt = "Change the other one",
            continuesFrom = from,
            repoPath = repo,
            baseRef,
            chat = false,
            allowedWorkers = new[] { "fake-b" },
            skipPlan = true,
        });

    private async Task<JsonElement> RejectedAsync(object body)
    {
        var response = await _client.PostAsJsonAsync("/jobs", body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
    }

    private async Task AssertPendingAsync(string from, string repo)
    {
        var errors = await RejectedAsync(new { prompt = "Elsewhere", continuesFrom = from, repoPath = repo });
        Assert.Equal(Pending, errors.GetProperty("repoPath")[0].GetString());
    }

    private async Task MergeAsync(string jobId)
    {
        var response = await _client.PostAsync($"/jobs/{jobId}/merge", null);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.True((await _client.GetJobAsync(jobId)).Merged);
    }

    private static void AssertDeliveredIn(JobState job, TempGitRepo repo)
    {
        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.False(job.Chat);
        Assert.False(job.Question);
        Assert.Equal(repo.Path, job.RepoPath);
        Assert.Equal("HEAD", job.BaseRef);
        Assert.Equal(repo.InitialCommit, job.BaseCommit);
        Assert.StartsWith("capataz/", job.IntegrationBranch);
    }

    [Fact]
    public async Task A_chat_without_a_folder_gets_one_and_changes_it_on_a_separate_branch()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var chat = await RunJobAsync(new { prompt = "Talk about pelicans", chat = true, allowedWorkers = new[] { "fake-noop" } });
        Assert.True(chat.Status == JobStatus.Completed, chat.Reason);
        Assert.Equal("", chat.RepoPath);

        var job = await ChangeInAsync(chat.Id, repo.Path);

        AssertDeliveredIn(job, repo);
        Assert.Equal(chat.Id, job.ContinuesFrom);
        Assert.Equal(repo.InitialCommit, (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim());
        var prompt = (await _factory.Services.GetRequiredService<IEventStore>().ReadJobAsync(job.Id))
            .First(e => e.Type == EventTypes.TaskCreated).GetPayload<TaskCreated>().Prompt;
        Assert.Contains("Talk about pelicans", prompt);
    }

    [Fact]
    public async Task A_chat_with_a_folder_changes_it_once_the_chat_is_turned_off()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var chat = await RunJobAsync(new { repoPath = repo.Path, prompt = "Say hi", chat = true, allowedWorkers = new[] { "fake-noop" } });
        Assert.True(chat.Status == JobStatus.Completed, chat.Reason);

        var job = await RunJobAsync(new { prompt = "Now change it", continuesFrom = chat.Id, chat = false, allowedWorkers = new[] { "fake-a" }, skipPlan = true });

        AssertDeliveredIn(job, repo);
    }

    [Fact]
    public async Task Changing_the_folder_is_refused_while_the_delivery_is_pending()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var other = await TempGitRepo.CreateAsync();
        var delivered = await DeliverAsync(repo.Path);

        await AssertPendingAsync(delivered.Id, other.Path);

        var errors = await RejectedAsync(new { prompt = "Just talk", continuesFrom = delivered.Id, chat = true, detachRepo = true });
        Assert.Equal(Pending, errors.GetProperty("repoPath")[0].GetString());
    }

    [Fact]
    public async Task A_question_after_a_pending_delivery_does_not_release_the_folder()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var other = await TempGitRepo.CreateAsync();
        var delivered = await DeliverAsync(repo.Path);
        var question = await AskAsync((await AskAsync(delivered.Id)).Id);

        await AssertPendingAsync(question.Id, other.Path);
    }

    [Fact]
    public async Task Changing_the_folder_is_accepted_after_a_merge()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var other = await TempGitRepo.CreateAsync();
        var delivered = await DeliverAsync(repo.Path);
        await MergeAsync(delivered.Id);

        AssertDeliveredIn(await ChangeInAsync(delivered.Id, other.Path), other);
    }

    [Fact]
    public async Task Changing_the_folder_is_accepted_after_a_discard()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var other = await TempGitRepo.CreateAsync();
        var delivered = await DeliverAsync(repo.Path);
        Assert.True((await _client.PostAsync($"/jobs/{delivered.Id}/discard", null)).IsSuccessStatusCode);

        AssertDeliveredIn(await ChangeInAsync(delivered.Id, other.Path), other);
    }

    [Fact]
    public async Task Changing_the_folder_is_accepted_after_a_merge_followed_by_a_question()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var other = await TempGitRepo.CreateAsync();
        var delivered = await DeliverAsync(repo.Path);
        await MergeAsync(delivered.Id);
        var question = await AskAsync(delivered.Id);

        AssertDeliveredIn(await ChangeInAsync(question.Id, other.Path), other);
    }

    [Fact]
    public async Task A_deleted_old_folder_does_not_hold_the_session()
    {
        using var other = await TempGitRepo.CreateAsync();
        string id;
        using (var repo = await TempGitRepo.CreateAsync())
            id = (await DeliverAsync(repo.Path)).Id;

        AssertDeliveredIn(await ChangeInAsync(id, other.Path), other);
    }

    [Fact]
    public async Task A_deleted_old_branch_does_not_hold_the_session()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var other = await TempGitRepo.CreateAsync();
        var delivered = await DeliverAsync(repo.Path);
        await repo.Git.RunCheckedAsync(repo.Path, ["branch", "-D", delivered.IntegrationBranch!]);

        AssertDeliveredIn(await ChangeInAsync(delivered.Id, other.Path), other);
    }

    [Fact]
    public async Task The_new_folder_starts_at_the_base_the_request_names()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var other = await TempGitRepo.CreateAsync();
        var delivered = await DeliverAsync(repo.Path);
        await MergeAsync(delivered.Id);
        await other.Git.RunCheckedAsync(other.Path, ["branch", "stable"]);

        var job = await ChangeInAsync(delivered.Id, other.Path, "stable");

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal(other.Path, job.RepoPath);
        Assert.Equal("stable", job.BaseRef);
        Assert.Equal(other.InitialCommit, job.BaseCommit);
    }

    [Fact]
    public async Task The_commands_of_the_old_folder_do_not_leak()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var other = await TempGitRepo.CreateAsync();
        var delivered = await DeliverAsync(repo.Path);
        Assert.Equal(PassingBuild, delivered.TestCommand);
        await MergeAsync(delivered.Id);

        var job = await ChangeInAsync(delivered.Id, other.Path);

        AssertDeliveredIn(job, other);
        Assert.Null(job.TestCommand);
        Assert.Null(job.BuildCommand);
    }

    [Fact]
    public async Task Detaching_in_a_workspace_with_a_repository_leaves_the_session_without_a_folder()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var workspace = (await _factory.Services.GetRequiredService<IWorkspaceStore>()
            .CreateAsync(new WorkspaceUpsert("with-repo", RepoPath: repo.Path))).Workspace.Id;
        var first = await RunJobAsync(new { prompt = "Say hi", chat = true, workspaceId = workspace, allowedWorkers = new[] { "fake-noop" } });
        Assert.True(first.Status == JobStatus.Completed, first.Reason);
        Assert.Equal(repo.Path, first.RepoPath);

        var detached = await RunJobAsync(new { prompt = "Without the folder", continuesFrom = first.Id, detachRepo = true, allowedWorkers = new[] { "fake-noop" } });
        Assert.True(detached.Status == JobStatus.Completed, detached.Reason);
        Assert.True(detached.Chat);
        Assert.Equal("", detached.RepoPath);
        Assert.Equal(workspace, detached.WorkspaceId);

        // The repository of the workspace does not come back with the next prompt.
        var next = await RunJobAsync(new { prompt = "Still talking", continuesFrom = detached.Id, allowedWorkers = new[] { "fake-noop" } });
        Assert.True(next.Status == JobStatus.Completed, next.Reason);
        Assert.Equal("", next.RepoPath);

        var errors = await RejectedAsync(new { prompt = "Change it", continuesFrom = next.Id, chat = false });
        Assert.True(errors.TryGetProperty("repoPath", out _));
    }

    [Fact]
    public async Task A_new_session_can_leave_out_the_repository_of_its_workspace()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var workspace = (await _factory.Services.GetRequiredService<IWorkspaceStore>()
            .CreateAsync(new WorkspaceUpsert("left-out", RepoPath: repo.Path))).Workspace.Id;

        var first = await RunJobAsync(new { prompt = "Just talk", chat = true, workspaceId = workspace, detachRepo = true, allowedWorkers = new[] { "fake-noop" } });
        Assert.True(first.Status == JobStatus.Completed, first.Reason);
        Assert.Equal("", first.RepoPath);
        Assert.Equal(workspace, first.WorkspaceId);

        // Nor does it come back with the second prompt.
        var next = await RunJobAsync(new { prompt = "Still talking", continuesFrom = first.Id, chat = true, allowedWorkers = new[] { "fake-noop" } });
        Assert.True(next.Status == JobStatus.Completed, next.Reason);
        Assert.Equal("", next.RepoPath);

        var both = await RejectedAsync(new { prompt = "Talk", chat = true, repoPath = repo.Path, detachRepo = true });
        Assert.True(both.TryGetProperty("repoPath", out _));
        var change = await RejectedAsync(new { prompt = "Change it", chat = false, workspaceId = workspace, detachRepo = true });
        Assert.True(change.TryGetProperty("detachRepo", out _));
    }

    [Fact]
    public async Task Detaching_without_chat_is_an_error()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var chat = await RunJobAsync(new { repoPath = repo.Path, prompt = "Say hi", chat = true, allowedWorkers = new[] { "fake-noop" } });

        var errors = await RejectedAsync(new { prompt = "Change it", continuesFrom = chat.Id, chat = false, detachRepo = true });

        Assert.True(errors.TryGetProperty("detachRepo", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_continuation_in_the_same_folder_is_unchanged(bool namesTheFolder)
    {
        using var repo = await TempGitRepo.CreateAsync();
        var delivered = await DeliverAsync(repo.Path);

        var job = await RunJobAsync(new
        {
            prompt = "Go on",
            continuesFrom = delivered.Id,
            repoPath = namesTheFolder ? repo.Path : null,
            allowedWorkers = new[] { "fake-b" },
            skipPlan = true,
        });

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal(delivered.RepoPath, job.RepoPath);
        Assert.Equal(delivered.IntegrationBranch, job.BaseRef);
        Assert.Equal(delivered.IntegrationCommit, job.BaseCommit);
        Assert.Equal(PassingBuild, job.TestCommand);
        Assert.Equal(PassingBuild, job.BuildCommand);
    }
}
