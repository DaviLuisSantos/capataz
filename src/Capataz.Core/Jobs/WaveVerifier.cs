using Capataz.Core.Git;
using Capataz.Core.Verification;

namespace Capataz.Core.Jobs;

/// <summary>
/// What one wave check found. <paramref name="Skipped"/> says why nothing ran (a merge conflict, left to the integration);
/// <paramref name="Result"/> is null then.
/// </summary>
public sealed record WaveCheck(string? Commit, VerificationResult? Result, string? Skipped)
{
    public bool Failed => Result is { Passed: false, Cancelled: false };
}

/// <summary>
/// Verifies the merged result of a wave's <c>verifyAlone: false</c> subtasks (see <see cref="CapatazOptions.VerifyEachWave"/>):
/// their branches are merged on the job's base in a throwaway detached worktree, and the command runs once on that commit.
/// No branch is created or moved.
/// </summary>
public sealed class WaveVerifier(JobVerifier verifier, WorktreeManager worktrees, DataPaths paths)
{
    /// <summary>
    /// Plan waves: 0 for a subtask without dependencies, else one more than its deepest dependency. Subtasks of the same
    /// wave can all run at once.
    /// </summary>
    public static Dictionary<string, int> Levels(Plan plan)
    {
        var byId = plan.Subtasks.ToDictionary(s => s.Id);
        var levels = new Dictionary<string, int>();
        int Level(string id, HashSet<string> visiting)
        {
            if (levels.TryGetValue(id, out var known))
                return known;
            if (!visiting.Add(id) || !byId.TryGetValue(id, out var s))
                return 0; // a cycle or an unknown dependency: the plan validator rejects both before this runs
            var level = s.DependsOn.Count == 0 ? 0 : s.DependsOn.Max(d => Level(d, visiting)) + 1;
            visiting.Remove(id);
            levels[id] = level;
            return level;
        }
        foreach (var s in plan.Subtasks)
            Level(s.Id, []);
        return levels;
    }

    public async Task<WaveCheck> VerifyAsync(
        string jobId, string repoPath, string baseCommit, int wave, IReadOnlyList<string> branches, string command, CancellationToken ct)
    {
        string commit;
        if (branches.Count == 1)
        {
            commit = await worktrees.ResolveCommitAsync(repoPath, branches[0], ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"The branch '{branches[0]}' does not exist.");
        }
        else
        {
            var path = Path.Combine(paths.WorktreesDirectory, $"wave-{jobId[^Math.Min(8, jobId.Length)..]}-{wave}");
            if (Directory.Exists(path))
                await worktrees.RemoveWorktreeAsync(repoPath, path, CancellationToken.None).ConfigureAwait(false);
            try
            {
                await worktrees.CreateDetachedWorktreeAsync(repoPath, path, baseCommit, ct).ConfigureAwait(false);
                var merge = await worktrees.MergeAsync(path, branches, ct).ConfigureAwait(false);
                if (!merge.Succeeded)
                    return new WaveCheck(null, null, $"merge conflict with {merge.ConflictBranch}: {string.Join(", ", merge.ConflictFiles)}");
                commit = merge.HeadCommit!;
            }
            finally
            {
                if (Directory.Exists(path))
                    await worktrees.RemoveWorktreeAsync(repoPath, path, CancellationToken.None).ConfigureAwait(false);
            }
        }

        var result = await verifier.VerifyQuietAsync(jobId, repoPath, commit, command, $"wave{wave}", ct).ConfigureAwait(false);
        return new WaveCheck(commit, result, null);
    }
}
