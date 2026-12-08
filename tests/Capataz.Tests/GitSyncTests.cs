using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>Pull and push requests: run by the server on the user's branch, without lead or worker.</summary>
public class GitSyncTests : IClassFixture<GitSyncTests.Host>
{
    public sealed class Host : IDisposable
    {
        public CapatazFactory Factory { get; } = new();
        public HttpClient Client { get; }

        public Host() => Client = Factory.CreateClient();

        public void Dispose() => Factory.Dispose();
    }

    private readonly CapatazFactory _factory;
    private readonly HttpClient _client;

    public GitSyncTests(Host host)
    {
        _factory = host.Factory;
        _client = host.Client;
        _factory.Lead.Reset();
    }

    [Theory]
    [InlineData("faça pull e push", "sync", null)]
    [InlineData("Faça push e pull.", "sync", null)]
    [InlineData("git pull", "pull", null)]
    [InlineData("pode fazer o push na main?", "push", "main")]
    [InlineData("dá um pull, depois push por favor", "sync", null)]
    [InlineData("sincroniza com o remoto", "sync", null)]
    public void A_git_request_is_recognised(string prompt, string operation, string? branch) =>
        Assert.Equal(new GitSyncRequest(operation, branch), GitSyncRequest.Parse(prompt));

    [Theory]
    [InlineData("como fazer push?")]
    [InlineData("faça push e abra um PR")]
    [InlineData("adicione um botão de push")]
    [InlineData("implemente push notifications")]
    [InlineData("sincroniza")]
    [InlineData("faça push --force")]
    [InlineData("faça pull da branch feature/x")]
    public void Anything_else_is_not_a_git_request(string prompt) => Assert.Null(GitSyncRequest.Parse(prompt));

    private static async Task<string> GitAsync(string path, params string[] args)
    {
        var git = new Capataz.Core.Git.GitClient();
        return (await git.RunCheckedAsync(path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", .. args])).Trim();
    }

    /// <summary>A repository tracking a bare one; the merge made by the server needs an identity of the repository.</summary>
    private static async Task<(TempGitRepo Repo, TempDir Remote)> TrackedAsync()
    {
        var repo = await TempGitRepo.CreateAsync();
        var remote = new TempDir("capataz-bare");
        await GitAsync(remote.Path, "init", "-q", "--bare", "-b", "main");
        await GitAsync(repo.Path, "config", "user.name", "Test");
        await GitAsync(repo.Path, "config", "user.email", "test@localhost");
        await GitAsync(repo.Path, "config", "commit.gpgsign", "false");
        await GitAsync(repo.Path, "remote", "add", "origin", remote.Path);
        await GitAsync(repo.Path, "push", "-q", "-u", "origin", "main");
        return (repo, remote);
    }

    private static async Task<string> CommitAsync(string path, string file, string content)
    {
        await File.WriteAllTextAsync(Path.Combine(path, file), content);
        await GitAsync(path, "add", file);
        await GitAsync(path, "commit", "-q", "-m", file);
        return await GitAsync(path, "rev-parse", "HEAD");
    }

    /// <summary>Puts one commit on the remote that the checkout lacks.</summary>
    private static async Task<string> RemoteCommitAsync(TempGitRepo repo, string file, string content)
    {
        var commit = await CommitAsync(repo.Path, file, content);
        await GitAsync(repo.Path, "push", "-q", "origin", "main");
        await GitAsync(repo.Path, "reset", "-q", "--hard", "HEAD~1");
        return commit;
    }

    private async Task<JobState> RunAsync(TempGitRepo repo, string prompt, string? testCommand = null)
    {
        var created = await _client.CreateJobAsync(new { repoPath = repo.Path, prompt, testCommand });
        return await _client.WaitForJobTerminalAsync(created.Id);
    }

    [Fact]
    public async Task Pull_and_push_merges_verifies_and_pushes()
    {
        var (repo, remote) = await TrackedAsync();
        using var _ = repo;
        using var __ = remote;
        var theirs = await RemoteCommitAsync(repo, "remote.txt", "remote");
        var ours = await CommitAsync(repo.Path, "local.txt", "local");

        var job = await RunAsync(repo, "faça pull e push", "git --version");

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Contains("Push feito", job.Answer);
        var head = await GitAsync(repo.Path, "rev-parse", "HEAD");
        Assert.Equal(head, await GitAsync(remote.Path, "rev-parse", "main"));
        Assert.Equal($"{ours} {theirs}", await GitAsync(repo.Path, "log", "-1", "--format=%P"));
        Assert.Equal(0, _factory.Lead.Calls);
        Assert.Empty(job.Subtasks);
        Assert.Equal(0m, job.EstimatedCostUsd);
    }

    [Fact]
    public async Task A_failed_verification_changes_nothing()
    {
        var (repo, remote) = await TrackedAsync();
        using var _ = repo;
        using var __ = remote;
        var theirs = await RemoteCommitAsync(repo, "remote.txt", "remote");
        var ours = await CommitAsync(repo.Path, "local.txt", "local");

        var job = await RunAsync(repo, "pull e push", "git no-such-command");

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Contains("falhou", job.Reason);
        Assert.Equal(ours, await GitAsync(repo.Path, "rev-parse", "HEAD"));
        Assert.Equal(theirs, await GitAsync(remote.Path, "rev-parse", "main"));
    }

    [Fact]
    public async Task A_conflict_changes_nothing()
    {
        var (repo, remote) = await TrackedAsync();
        using var _ = repo;
        using var __ = remote;
        var theirs = await RemoteCommitAsync(repo, "same.txt", "remote");
        var ours = await CommitAsync(repo.Path, "same.txt", "local");

        var job = await RunAsync(repo, "pull e push");

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Contains("same.txt", job.Reason);
        Assert.Equal(ours, await GitAsync(repo.Path, "rev-parse", "HEAD"));
        Assert.Equal("", await GitAsync(repo.Path, "status", "--porcelain"));
        Assert.Equal(theirs, await GitAsync(remote.Path, "rev-parse", "main"));
    }

    [Fact]
    public async Task Pull_fast_forwards_and_keeps_untracked_files()
    {
        var (repo, remote) = await TrackedAsync();
        using var _ = repo;
        using var __ = remote;
        var theirs = await RemoteCommitAsync(repo, "remote.txt", "remote");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "notes.txt"), "mine");

        var job = await RunAsync(repo, "git pull");

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal(theirs, await GitAsync(repo.Path, "rev-parse", "HEAD"));
        Assert.True(File.Exists(Path.Combine(repo.Path, "notes.txt")));
    }

    [Fact]
    public async Task Push_alone_stops_when_the_remote_is_ahead()
    {
        var (repo, remote) = await TrackedAsync();
        using var _ = repo;
        using var __ = remote;
        var theirs = await RemoteCommitAsync(repo, "remote.txt", "remote");
        await CommitAsync(repo.Path, "local.txt", "local");

        var job = await RunAsync(repo, "faça push");

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Contains("pull e push", job.Reason);
        Assert.Equal(theirs, await GitAsync(remote.Path, "rev-parse", "main"));
    }

    /// <summary>The branch was merged and deleted on the remote; the local one still points to it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_branch_whose_remote_branch_was_deleted_fails_with_the_reason(bool alreadyPruned)
    {
        var (repo, remote) = await TrackedAsync();
        using var _ = repo;
        using var __ = remote;
        await GitAsync(repo.Path, "switch", "-q", "-c", "feature");
        await GitAsync(repo.Path, "push", "-q", "-u", "origin", "feature");
        await GitAsync(remote.Path, "branch", "-q", "-D", "feature");
        if (alreadyPruned)
            await GitAsync(repo.Path, "fetch", "-q", "--prune");
        var head = await GitAsync(repo.Path, "rev-parse", "HEAD");

        var job = await RunAsync(repo, "faça pull");

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Contains("não existe mais", job.Reason);
        Assert.DoesNotContain("internal error", job.Reason);
        Assert.Equal(head, await GitAsync(repo.Path, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task A_repository_without_upstream_fails_with_the_reason()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var job = await RunAsync(repo, "git push");

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Contains("branch remota", job.Reason);
    }
}
