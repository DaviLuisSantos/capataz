using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>
/// A crash between the commit and the projection: the subtask branch holds a commit with the Capataz-Subtask trailer
/// and the task was verified, but the job never marked the subtask as succeeded. Resuming does not redo it.
/// </summary>
public sealed class ResumeIdempotencyTests : IAsyncLifetime
{
    private readonly CapatazFactory _factory = new();
    private TempGitRepo _repo = null!;
    private WebApplicationFactory<Program>? _host;

    public async Task InitializeAsync()
    {
        _repo = await TempGitRepo.CreateAsync();
        _host = _factory.WithWebHostBuilder(_ => { });
        _ = _host.CreateClient();
    }

    public Task DisposeAsync()
    {
        _host?.Dispose();
        _factory.Dispose();
        _repo.Dispose();
        return Task.CompletedTask;
    }

    private static Subtask A() => new("A", "Subtask A", "Do A", ["A.txt"], [], "A exists", "fake-a");

    /// <summary>An interrupted job whose subtask A has a commit on its branch and no succeeded projection.</summary>
    private async Task<(string JobId, string TaskId)> SeedCrashedJobAsync(string? trailerSubtask, bool taskVerified)
    {
        var store = _host!.Services.GetRequiredService<IEventStore>();
        var worktrees = _host.Services.GetRequiredService<WorktreeManager>();
        var jobId = Guid.CreateVersion7().ToString("N");
        var taskId = Guid.CreateVersion7().ToString("N");
        var scope = new EventScope(jobId, null);
        var branch = JobScheduler.BranchName(jobId, "A");

        await store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated(_repo.Path, "Build", null, null, ["fake-a"], "HEAD", _repo.InitialCommit, false), scope);
        await store.AppendAsync(jobId, JobEventTypes.PlanCreated,
            new PlanCreated(1, new Plan([A()], "plan"), [], []), scope);
        await store.AppendAsync(jobId, JobEventTypes.SubtaskScheduled,
            new SubtaskScheduled("A", taskId, "fake-a", branch, []), scope);

        var wt = Path.Combine(Path.GetTempPath(), "capataz-seed-" + jobId[^8..]);
        await worktrees.CreateBranchWorktreeAsync(_repo.Path, wt, branch, _repo.InitialCommit);
        await File.WriteAllTextAsync(Path.Combine(wt, "A.txt"), "a\n");
        var message = trailerSubtask is null ? "work" : CommitTrailers.Append("work", taskId, trailerSubtask);
        await worktrees.CommitAllAsync(wt, message);
        await worktrees.RemoveWorktreeAsync(_repo.Path, wt);

        if (taskVerified)
            await store.AppendAsync(taskId, EventTypes.TaskCompleted, new TaskCompleted(true));

        await store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed("interrupted", []), scope);
        return (jobId, taskId);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_committed_and_verified_subtask_is_kept_without_the_succeeded_projection()
    {
        var (jobId, _) = await SeedCrashedJobAsync("A", taskVerified: true);

        var result = await _host!.Services.GetRequiredService<JobService>().ResumeAsync(jobId);

        Assert.Equal(JobResumeStatus.Resumed, result.Status);
        Assert.Equal(["A"], result.Reused);
        var worktrees = _host.Services.GetRequiredService<WorktreeManager>();
        Assert.True(await worktrees.BranchExistsAsync(_repo.Path, JobScheduler.BranchName(jobId, "A")));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_commit_without_the_trailer_is_redone()
    {
        var (jobId, _) = await SeedCrashedJobAsync(trailerSubtask: null, taskVerified: true);

        var result = await _host!.Services.GetRequiredService<JobService>().ResumeAsync(jobId);

        Assert.Equal(JobResumeStatus.Resumed, result.Status);
        Assert.Empty(result.Reused);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_commit_whose_task_was_not_verified_is_redone()
    {
        var (jobId, _) = await SeedCrashedJobAsync("A", taskVerified: false);

        var result = await _host!.Services.GetRequiredService<JobService>().ResumeAsync(jobId);

        Assert.Equal(JobResumeStatus.Resumed, result.Status);
        Assert.Empty(result.Reused);
    }
}
