using Capataz.Core.Config;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Kinds;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// The review of an accepted commit by a model: what it blocks goes to a repair, and it looks again at what the repair left. A
/// delivery that nobody could review, or that is still blocked after the last repair, is accepted as unverified; so is the
/// accepted commit when the stages or the test command no longer pass after a repair. A repair that leaves more to block than there
/// was is taken off the branch, and one more starts from the commit before it; when that one is no better, the commit is accepted,
/// also as unverified. Kinds without a rubric are left alone.
/// </summary>
/// <typeparam name="TStarted">The payload of the event of a review that starts.</typeparam>
/// <typeparam name="TFinished">The payload of the event of a review that ended or did not happen.</typeparam>
public abstract class ReviewStep<TStarted, TFinished>(CheckStep checks, IKindRegistry kinds, IEventStore store, IOptions<CapatazOptions> options)
    where TFinished : class
{
    /// <summary>A model's taste can keep moving: past this, only a repair that left less to block than there was gets one more.</summary>
    private const int MaxRepairs = 2;

    // The prompt of a repair keeps the end of a long list, and what blocks comes first.
    private const int MaxLines = 50;

    protected abstract RepairKind Repair { get; }

    /// <summary>The detail of the failure when the findings could not be repaired.</summary>
    protected abstract string FailureDetail { get; }

    /// <summary>Whether a delivery whose findings could not be repaired is still handed over, unverified, instead of failing the job.</summary>
    protected virtual bool KeepsUnrepaired => false;

    protected abstract (string Started, string Finished) EventNames { get; }

    protected abstract string? RubricOf(KindDefinition kind);

    /// <summary>The provider a review would ask first; null when there is none.</summary>
    protected abstract (string Provider, string? Model)? Choose();

    /// <summary>Why there is no review when <see cref="Choose"/> gives nobody.</summary>
    protected abstract string NobodyReason { get; }

    protected abstract TStarted Started(string provider, string? model, string commit);

    protected abstract Task<TFinished> ReviewAsync(JobDelivery delivery, string commit, KindDefinition kind,
        IReadOnlyList<CheckFinished> stages, CancellationToken ct);

    /// <summary>The end of a review that did not happen: the delivery is unverified.</summary>
    protected abstract TFinished Skipped(string commit, string reason);

    protected abstract TFinished Cancelled(string commit);

    protected abstract CriticReview? ReviewOf(TFinished finished);

    /// <summary>The same end of a review, to be written again: without what it cost, which the first one already counts.</summary>
    protected abstract TFinished Restated(TFinished finished);

    /// <summary>
    /// The part of the delivery a finding is about; null when it stands for itself. Several remarks on one part are one defect: how
    /// many sentences a model spends on it must not make a repair look worse than what it repaired.
    /// </summary>
    protected virtual string? PlaceOf(CriticFinding finding) => null;

    /// <summary>A blocking finding as the repair reads it.</summary>
    protected abstract string Format(CriticFinding finding);

    public async Task<CheckStepResult> RunAsync(JobDelivery delivery, string branch, CheckStepResult accepted, CancellationToken ct)
    {
        if (accepted.Commit is not { } commit || Kind(delivery.Job) is not { } kind)
            return accepted;

        Reviewed? best = null;
        var limit = Math.Min(MaxRepairs, options.Value.Checks.MaxRepairRounds);
        var (undone, extended) = (false, false);
        try
        {
            for (var repairs = 0; ; repairs++)
            {
                var look = await LookAsync(delivery, commit, kind, accepted.Stages ?? [], ct).ConfigureAwait(false);
                // Another repair would start from a worse commit. A review that did not happen blocks nothing and is not compared.
                if (best is not null && look.Places > best.Look.Places)
                {
                    await checks.UndoAsync(delivery, branch, best.Accepted, best.Mark, commit).ConfigureAwait(false);
                    // Whoever reads the log takes the last review, which would be the one of the discarded commit.
                    await FinishAsync(delivery.JobId, Restated(best.Look.Finished)).ConfigureAwait(false);
                    if (undone)
                        return best.Accepted;
                    // What was undone left nothing: it does not use up a repair, once.
                    (undone, limit) = (true, limit + 1);
                    accepted = best.Accepted;
                    commit = accepted.Commit!;
                    look = best.Look with { Findings = [.. best.Look.Findings, UndoneNote] };
                }
                if (look.Blocking == 0)
                    return accepted;
                if (repairs > 0 && repairs >= limit)
                {
                    if (extended || undone || look.Places >= best?.Look.Places || limit >= options.Value.Checks.MaxRepairRounds)
                        return accepted;
                    (extended, limit) = (true, limit + 1);
                }
                best = new Reviewed(accepted, look, await checks.MarkAsync(delivery.JobId, ct).ConfigureAwait(false));
                accepted = await checks.RepairAsync(delivery, branch, accepted, Repair, look.Findings, FailureDetail, KeepsUnrepaired, ct).ConfigureAwait(false);
                // The same commit: there was no repair or it was undone, and the last look, which blocks it, already says it is unverified.
                if (accepted.Commit is not { } repaired || string.Equals(repaired, commit, StringComparison.OrdinalIgnoreCase))
                    return accepted;
                commit = repaired;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new CheckStepResult(null, true, null, []);
        }
    }

    /// <summary>The kind of the job; null when it has no rubric for this review.</summary>
    private KindDefinition? Kind(JobCreated job)
    {
        var name = JobKinds.Normalize(job.Kind);
        if (name == JobKinds.Code)
            return null;

        KindDefinition kind;
        try
        {
            kind = kinds.Resolve(name, RepoConfig.Load(job.RepoPath));
        }
        catch (InvalidDataException)
        {
            kind = kinds.Resolve(name, null);
        }

        return string.IsNullOrWhiteSpace(RubricOf(kind)) ? null : kind;
    }

    /// <summary>
    /// Reviews once, writing the events; the findings are what a repair has to fix, none when nothing blocks. The warnings go along: they
    /// start no repair, and would otherwise be read by nobody who can act on them.
    /// </summary>
    private async Task<Look> LookAsync(JobDelivery delivery, string commit, KindDefinition kind,
        IReadOnlyList<CheckFinished> stages, CancellationToken ct)
    {
        var jobId = delivery.JobId;
        if (Choose() is not { } chosen)
        {
            var skipped = Skipped(commit, NobodyReason);
            await FinishAsync(jobId, skipped).ConfigureAwait(false);
            return new Look(skipped, 0, 0, []);
        }

        await store.AppendAsync(jobId, EventNames.Started, Started(chosen.Provider, chosen.Model, commit),
            new EventScope(jobId, null), ct).ConfigureAwait(false);

        TFinished finished;
        try
        {
            finished = await ReviewAsync(delivery, commit, kind, stages, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            await FinishAsync(jobId, Cancelled(commit)).ConfigureAwait(false);
            throw new OperationCanceledException(ct);
        }
        catch (Exception e)
        {
            finished = Skipped(commit, $"the {ReviewName} failed: {e.Message}");
        }

        await FinishAsync(jobId, finished).ConfigureAwait(false);
        var found = ReviewOf(finished)?.Findings ?? [];
        var blocked = found.Where(f => f.Severity == "blocking").ToList();
        var places = blocked.Select((f, i) => PlaceOf(f) ?? $"#{i}").Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var blocking = blocked.Select(Format).ToList();
        var warnings = found.Where(f => f.Severity == "warning").Select(Format).ToList();
        if (blocking.Count == 0 || warnings.Count == 0)
            return new Look(finished, blocking.Count, places, blocking);
        List<string> all = [.. blocking, SecondaryTitle, .. warnings];
        return new Look(finished, blocking.Count, places, all.Sum(f => f.Split('\n').Length) <= MaxLines ? all : blocking);
    }

    internal const string UndoneNote =
        "An earlier correction of these left more defects than it solved, and was undone. Change only what they need, and leave the rest as it is.";

    internal const string SecondaryTitle = "Secondary, not blocking. Check each one, and correct it when it is right:";

    /// <summary>The review, in a sentence ("visual review").</summary>
    protected abstract string ReviewName { get; }

    private Task FinishAsync(string jobId, TFinished finished) =>
        store.AppendAsync(jobId, EventNames.Finished, finished, new EventScope(jobId, null), CancellationToken.None);

    /// <param name="Blocking">How many findings block; <paramref name="Findings"/> may also have the warnings.</param>
    /// <param name="Places">In how many parts of the delivery they are.</param>
    private sealed record Look(TFinished Finished, int Blocking, int Places, IReadOnlyList<string> Findings);

    /// <summary>The commit with the fewest blocked parts so far; on a tie, the newest.</summary>
    /// <param name="Mark">Where the log was after the review and before the repair (<see cref="CheckStep.MarkAsync"/>).</param>
    private sealed record Reviewed(CheckStepResult Accepted, Look Look, long Mark);
}
