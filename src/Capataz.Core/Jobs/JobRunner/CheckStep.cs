using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Runs the integration stages on the integrated commit, sending what they find back to be repaired.</summary>
public sealed class CheckStep(CheckPipeline pipeline, Func<RepairRequest, CancellationToken, Task<RepairOutcome>> repair,
    IOptions<CapatazOptions> options)
{
    private const string Integration = "integration";

    /// <summary>The commit that passed (a repair's, when there was one), a failure or a cancellation.</summary>
    public async Task<CheckStepResult> RunAsync(JobDelivery delivery, string branch, string commit, CancellationToken ct)
    {
        var (jobId, job) = (delivery.JobId, delivery.Job);
        var cancelled = new CheckStepResult(null, true, null, []);
        try
        {
            for (var round = 0; ; round++)
            {
                var run = await pipeline.RunAsync(jobId, job, Integration, commit, ct).ConfigureAwait(false);
                if (run.Cancelled)
                    return cancelled;
                if (run.Passed)
                    return new CheckStepResult(commit, false, null, [], run.Stages.Count > 0 ? run.Stages : null);

                // The pipeline stops at the blocking stage that failed: it is the last one.
                var failed = run.Stages[^1];
                // A strict check also fails on its warnings, so the repair gets them too, after what blocks.
                var found = failed.Findings.Where(f => f.Severity is "blocking" or "warning").OrderBy(f => f.Severity == "warning").ToList();
                var tail = found.Count > 0 ? CheckFindings.Format(found) : failed.OutputTail;
                var failure = new CheckStepResult(null, false, "checks failed and could not be repaired", tail);
                if (round >= options.Value.Checks.MaxRepairRounds)
                    return failure;

                var stages = await pipeline.StagesAsync(job, Integration, commit, ct).ConfigureAwait(false);
                var request = new RepairRequest(
                    jobId, null, RepairKind.CheckFindings, job.RepoPath, branch, delivery.OriginalPrompt, delivery.DefaultWorker,
                    stages.First(s => s.Id == failed.Stage).Command, [], tail, [], null, BaseCommit: job.BaseCommit);
                var outcome = await repair(request, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                    return cancelled;
                if (!IntegrationRepair.Succeeded(outcome))
                    return failure;
                commit = outcome.Commit!;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return cancelled;
        }
    }
}
