using Capataz.Core.Artifacts;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Verification;

namespace Capataz.Core.Jobs;

/// <summary>
/// Makes the log of a job say again what it said of a commit before the repairs taken off its branch. Whoever reads the log takes
/// the newest check, test run and files, which would be those of the discarded commit.
/// </summary>
/// <param name="recordTest"><see cref="JobVerifier.ReuseAsync"/>.</param>
public sealed class RepairUndo(IEventStore store, ArtifactStore artifacts,
    Func<string, string, string, VerificationResult, Task<VerificationResult>> recordTest)
{
    private const string PruneReason = "repair undone";
    private const string Integration = "integration";

    /// <summary>The point of the log <see cref="RestoreAsync"/> goes back to; taken before the repair starts.</summary>
    public async Task<long> MarkAsync(string jobId, CancellationToken ct) =>
        (await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false)).Select(e => e.Id).DefaultIfEmpty().Max();

    /// <summary>
    /// Removes the files kept since the mark and records again, where newer ones were written, the stages of the commit the branch
    /// went back to and the last test run before the mark. Not cancellable: half of it would mix two commits.
    /// </summary>
    public async Task RestoreAsync(string jobId, long mark, string commit, IReadOnlyList<CheckFinished> stages)
    {
        var events = await store.ReadJobAsync(jobId, 0, CancellationToken.None).ConfigureAwait(false);
        var before = events.Where(e => e.Id <= mark).ToList();
        var after = events.Where(e => e.Id > mark).ToList();

        var undone = after.Where(e => e.Type == JobEventTypes.RepairFinished).Select(e => e.GetPayload<RepairFinished>())
                .Count(r => r.Succeeded && r.Target == Integration)
            - after.Where(e => e.Type == JobEventTypes.RepairUndone).Sum(e => e.GetPayload<RepairUndone>().Repairs);
        if (undone > 0)
            await AppendAsync(jobId, JobEventTypes.RepairUndone, new RepairUndone(commit, undone)).ConfigureAwait(false);

        var pruned = after.Where(e => e.Type == JobEventTypes.ArtifactPruned).Select(e => e.GetPayload<ArtifactPruned>().Id)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var artifact in after.Where(e => e.Type == JobEventTypes.ArtifactStored).Select(e => e.GetPayload<ArtifactStored>()))
        {
            if (!pruned.Contains(artifact.Id))
                await artifacts.PruneAsync(jobId, artifact, PruneReason, CancellationToken.None).ConfigureAwait(false);
        }

        if (after.Any(e => e.Type == JobEventTypes.CheckFinished))
        {
            foreach (var stage in stages)
                await AppendAsync(jobId, JobEventTypes.CheckFinished, stage).ConfigureAwait(false);
        }

        if (after.Any(e => e.Type == JobEventTypes.JobVerifyFinished)
            && before.LastOrDefault(e => e.Type == JobEventTypes.JobVerifyStarted)?.GetPayload<JobVerifyStarted>() is { } started
            && before.LastOrDefault(e => e.Type == JobEventTypes.JobVerifyFinished)?.GetPayload<JobVerifyFinished>() is { } finished)
        {
            await recordTest(jobId, started.Commit, started.Command, new VerificationResult(
                finished.Passed, finished.ExitCode, finished.TimedOut, false, TimeSpan.Zero, finished.OutputTail)).ConfigureAwait(false);
        }
    }

    private Task AppendAsync<T>(string jobId, string type, T payload) =>
        store.AppendAsync(jobId, type, payload, new EventScope(jobId, null), CancellationToken.None);
}
