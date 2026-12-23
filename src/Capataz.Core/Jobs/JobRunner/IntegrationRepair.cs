using Capataz.Core.Git;
using Capataz.Core.Verification;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Jobs;

/// <summary>Repairs made on the integration branch itself.</summary>
internal sealed class IntegrationRepair(IRepairEngine repairEngine, WorktreeManager worktrees, ILogger logger)
{
    /// <summary>
    /// Runs the repair; <see cref="Succeeded"/> tells how it went. The commit of a successful one is the branch's new tip.
    /// </summary>
    internal async Task<RepairOutcome> RepairAsync(RepairRequest request, CancellationToken ct)
    {
        var repair = await repairEngine.RepairAsync(request, logger, ct).ConfigureAwait(false);
        if (Succeeded(repair))
            await EnsureBranchAtAsync(request.RepoPath, request.Branch, repair.Commit!, ct).ConfigureAwait(false);
        return repair;
    }

    internal static bool Succeeded(RepairOutcome repair) => repair.Succeeded && repair.Commit is not null;

    /// <summary>The repair engine commits on the integration branch itself; this guards the contract.</summary>
    private async Task EnsureBranchAtAsync(string repo, string branch, string commit, CancellationToken ct)
    {
        var tip = await worktrees.ResolveCommitAsync(repo, $"refs/heads/{branch}", ct).ConfigureAwait(false);
        if (!string.Equals(tip, commit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The repair commit {commit} is not the tip of {branch}.");
    }

    /// <summary>
    /// Takes the commits of a repair off the branch (see <see cref="BranchRepairs"/>). The branch is checked out nowhere: the repair
    /// engine removes its worktree.
    /// </summary>
    internal async Task<bool> RollBackAsync(string repo, string branch, string commit, string? discarded)
    {
        var tip = await worktrees.ResolveCommitAsync(repo, $"refs/heads/{branch}", CancellationToken.None).ConfigureAwait(false);
        if (string.Equals(tip, commit, StringComparison.OrdinalIgnoreCase))
            return true;
        var ours = tip is not null && (discarded is not null
            ? string.Equals(tip, discarded, StringComparison.OrdinalIgnoreCase)
            : await worktrees.IsAncestorAsync(repo, commit, tip, CancellationToken.None).ConfigureAwait(false));
        if (ours && await worktrees.TryMoveBranchAsync(repo, branch, commit, tip!, CancellationToken.None).ConfigureAwait(false))
            return true;
        logger.LogWarning("The branch {Branch} is at {Tip}: it was not moved back to {Commit}.", branch, tip, commit);
        return false;
    }

    /// <summary>A passed run of the test command made elsewhere (by the repair engine), with its last output.</summary>
    internal static VerificationResult Passed(IReadOnlyList<string> outputTail) =>
        new(true, 0, false, false, TimeSpan.Zero, outputTail);
}
