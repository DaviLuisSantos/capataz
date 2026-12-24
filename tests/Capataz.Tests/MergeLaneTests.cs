using System.Collections.Concurrent;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capataz.Tests;

public class MergeLaneTests
{
    private static Subtask S(string id, params string[] dependsOn) =>
        new(id, $"Title {id}", $"Do {id}", ["same.txt"], dependsOn, "done", "fake-" + id);

    /// <summary>Each subtask writes its own text in the same file, from the commit it was given.</summary>
    private sealed class CommittingRunner(CoreHarness h) : ISubtaskRunner
    {
        public ConcurrentDictionary<string, SubtaskRunRequest> Requests { get; } = new();

        public async Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            var id = request.Subtask.Id;
            Requests[id] = request;
            var path = Path.Combine(h.Paths.WorktreesDirectory, "test-" + id);
            await h.Worktrees.CreateBranchWorktreeAsync(request.RepoPath, path, request.Branch, request.BaseCommit, ct);
            await File.WriteAllTextAsync(Path.Combine(path, id == "C" ? "c.txt" : "same.txt"), id + "\n", ct);
            var commit = await h.Worktrees.CommitAllAsync(path, id, ct);
            await h.Worktrees.RemoveWorktreeAsync(request.RepoPath, path, ct);
            return new SubtaskOutcome(id, "task-" + id, true, null, commit!.Commit, ChangedFiles: commit.Files);
        }
    }

    private sealed class ConflictRepair(TempGitRepo repo, bool succeeds) : IRepairEngine
    {
        public ConcurrentQueue<RepairRequest> Calls { get; } = new();

        public async Task<RepairOutcome> RepairAsync(RepairRequest r, ILogger? log, CancellationToken ct)
        {
            Calls.Enqueue(r);
            if (!succeeds)
                return new RepairOutcome(false, null, 1, 0, [], null, 0m, 0m, "needs_human");
            var commit = (await repo.Git.RunCheckedAsync(r.RepoPath,
                ["commit-tree", r.MergeBranch + "^{tree}", "-p", r.Branch, "-p", r.MergeBranch!, "-m", "resolved"], ct)).Trim();
            await repo.Git.RunCheckedAsync(r.RepoPath, ["update-ref", "refs/heads/" + r.Branch, commit], ct);
            return new RepairOutcome(true, commit, 1, 0, [], null, 0m, 0m, null);
        }
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_conflict_is_found_before_the_next_subtask_starts(bool repaired)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2);
        var (jobId, job) = await h.CreateJobAsync(repo);
        var plan = new Plan([S("A"), S("B"), S("C", "A", "B")]);
        var runner = new CommittingRunner(h);
        var repair = new ConflictRepair(repo, repaired);
        var lane = new MergeLane(jobId, job, h.Store, repair, h.Worktrees, h.Paths, null, NullLogger.Instance);
        var swarm = new SwarmRun(plan, null, (_, _) => Task.FromResult(new AmendmentDraft(null)), ["fake"], lane);

        var result = await Build.JobScheduler(runner, h.Store, repair, worktrees: h.Worktrees, paths: h.Paths)
            .RunAsync(jobId, plan, job, 60, CancellationToken.None, swarm: swarm).WaitAsync(TestTimeouts.Flow);

        var call = Assert.Single(repair.Calls);
        Assert.Equal(["fake-A", "fake-B"], call.Sides!.Select(s => s.Worker).Order());
        var events = await h.Store.ReadJobAsync(jobId, 0, default);
        Assert.Contains(events, e => e.Type == JobEventTypes.SwarmNotice && e.GetPayload<SwarmNotice>().Kind == SwarmNotices.Conflict);
        Assert.False(await h.Worktrees.BranchExistsAsync(repo.Path, MergeLane.BranchName(jobId)));
        if (repaired)
        {
            Assert.True(result.Succeeded);
            // C starts from the repaired merge, not from the branches that conflict.
            Assert.Empty(runner.Requests["C"].MergeBranches);
            foreach (var branch in result.Branches)
                Assert.True(await h.Worktrees.IsAncestorAsync(repo.Path, branch, result.Integrated!));
            return;
        }
        // The one that came later is lost, with who needed it; the first one stays.
        Assert.DoesNotContain("C", runner.Requests.Keys);
        var kept = Assert.Single(result.Completed);
        Assert.True(await h.Worktrees.IsAncestorAsync(repo.Path, JobScheduler.BranchName(jobId, kept), result.Integrated!));
        var blocked = events.Single(e => e.Type == JobEventTypes.SubtaskBlocked).GetPayload<SubtaskBlocked>();
        Assert.Equal((BlockReasons.Conflict, false), (blocked.Reason, blocked.Kept));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_merge_that_breaks_the_build_is_named_and_nobody_starts_from_it()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(1);
        var (jobId, job) = await h.CreateJobAsync(repo);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The first check waits until the other merges arrived, so that one check covers them.
        var checks = 0;
        async Task<VerificationResult> CheckAsync(string commit, CancellationToken ct)
        {
            if (Interlocked.Increment(ref checks) == 1)
                await first.Task.WaitAsync(ct);
            var files = await h.Worktrees.ListFilesAsync(repo.Path, commit, ct);
            return new VerificationResult(!files.Contains("2.txt"), 1, false, false, TimeSpan.Zero, ["broken"]);
        }
        await using var lane = new MergeLane(jobId, job, h.Store, h.Repair, h.Worktrees, h.Paths, CheckAsync, NullLogger.Instance);
        for (var i = 1; i <= 3; i++)
        {
            var path = Path.Combine(h.Paths.WorktreesDirectory, "test-" + i);
            await h.Worktrees.CreateBranchWorktreeAsync(repo.Path, path, "part-" + i, job.BaseCommit);
            await File.WriteAllTextAsync(Path.Combine(path, i + ".txt"), "x");
            await h.Worktrees.CommitAllAsync(path, "part " + i);
            await h.Worktrees.RemoveWorktreeAsync(repo.Path, path);
            Assert.False((await lane.MergeAsync(S(i.ToString()), "part-" + i, [i + ".txt"], default)).Conflict);
        }
        first.SetResult();
        await lane.CheckedAsync().WaitAsync(TestTimeouts.Flow);

        var notice = (await h.Store.ReadJobAsync(jobId, 0, default))
            .Single(e => e.Type == JobEventTypes.SwarmNotice).GetPayload<SwarmNotice>();
        Assert.Equal((SwarmNotices.BuildBroken, "2"), (notice.Kind, notice.SubtaskId));
        var start = lane.StartOf(["1", "3"]);
        Assert.Equal(["3"], start.Missing);
        Assert.DoesNotContain("2.txt", await h.Worktrees.ListFilesAsync(repo.Path, start.Commit, default));
    }
}
