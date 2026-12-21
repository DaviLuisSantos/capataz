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

    /// <summary>A passed run of the test command made elsewhere (by the repair engine), with its last output.</summary>
    internal static VerificationResult Passed(IReadOnlyList<string> outputTail) =>
        new(true, 0, false, false, TimeSpan.Zero, outputTail);
}
