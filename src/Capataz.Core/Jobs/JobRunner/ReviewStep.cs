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
/// accepted commit when the stages or the test command no longer pass after a repair. Kinds without a rubric are left alone.
/// </summary>
/// <typeparam name="TStarted">The payload of the event of a review that starts.</typeparam>
/// <typeparam name="TFinished">The payload of the event of a review that ended or did not happen.</typeparam>
public abstract class ReviewStep<TStarted, TFinished>(CheckStep checks, IKindRegistry kinds, IEventStore store, IOptions<CapatazOptions> options)
    where TFinished : class
{
    /// <summary>A model's taste can keep moving: past this, a person decides.</summary>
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

    /// <summary>A blocking finding as the repair reads it.</summary>
    protected abstract string Format(CriticFinding finding);

    public async Task<CheckStepResult> RunAsync(JobDelivery delivery, string branch, CheckStepResult accepted, CancellationToken ct)
    {
        if (accepted.Commit is not { } commit || Kind(delivery.Job) is not { } kind)
            return accepted;

        try
        {
            for (var repairs = 0; ; repairs++)
            {
                var findings = await LookAsync(delivery, commit, kind, accepted.Stages ?? [], ct).ConfigureAwait(false);
                if (findings.Count == 0 || (repairs > 0 && repairs >= Math.Min(MaxRepairs, options.Value.Checks.MaxRepairRounds)))
                    return accepted;
                accepted = await checks.RepairAsync(delivery, branch, accepted, Repair, findings, FailureDetail, KeepsUnrepaired, ct).ConfigureAwait(false);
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
    /// Reviews once, writing the events; returns what a repair has to fix, none when nothing blocks. The warnings go along: they
    /// start no repair, and would otherwise be read by nobody who can act on them.
    /// </summary>
    private async Task<IReadOnlyList<string>> LookAsync(JobDelivery delivery, string commit, KindDefinition kind,
        IReadOnlyList<CheckFinished> stages, CancellationToken ct)
    {
        var jobId = delivery.JobId;
        if (Choose() is not { } chosen)
        {
            await FinishAsync(jobId, Skipped(commit, NobodyReason)).ConfigureAwait(false);
            return [];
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
        var blocking = found.Where(f => f.Severity == "blocking").Select(Format).ToList();
        var warnings = found.Where(f => f.Severity == "warning").Select(Format).ToList();
        if (blocking.Count == 0 || warnings.Count == 0)
            return blocking;
        List<string> all = [.. blocking, SecondaryTitle, .. warnings];
        return all.Sum(f => f.Split('\n').Length) <= MaxLines ? all : blocking;
    }

    internal const string SecondaryTitle = "Secondary, not blocking. Check each one, and correct it when it is right:";

    /// <summary>The review, in a sentence ("visual review").</summary>
    protected abstract string ReviewName { get; }

    private Task FinishAsync(string jobId, TFinished finished) =>
        store.AppendAsync(jobId, EventNames.Finished, finished, new EventScope(jobId, null), CancellationToken.None);
}
