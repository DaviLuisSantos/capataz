using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Drives one job: asks the lead for a plan (up to two attempts), validates it, runs it and writes the terminal event.</summary>
public sealed class JobRunner(
    ILead lead,
    JobScheduler scheduler,
    IEventStore store,
    IOptions<CapatazOptions> options,
    ILogger<JobRunner> logger)
{
    public const int MaxPlanAttempts = 2;
    public const string ShutdownReason = "interrupted (server shutting down)";
    public const string CancelledReason = "cancelled";

    /// <param name="ct">Cancelled by a user cancel or by the shutdown.</param>
    /// <param name="shutdown">Tells a shutdown apart from a user cancel.</param>
    public async Task RunAsync(string jobId, JobCreated job, CancellationToken ct, CancellationToken shutdown)
    {
        IReadOnlyList<string> completed = [];
        try
        {
            var plan = await PlanAsync(jobId, job, ct).ConfigureAwait(false);
            if (plan is null)
                return; // plan.rejected and job.failed are already written

            if (job.PlanOnly)
            {
                await AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(true, [], [])).ConfigureAwait(false);
                return;
            }

            var result = await scheduler.RunAsync(jobId, plan, job, options.Value.SubtaskTimeoutSeconds, ct).ConfigureAwait(false);
            completed = result.Completed;
            if (result.Cancelled)
                await AppendCancelledAsync(jobId, completed, shutdown).ConfigureAwait(false);
            else if (result.Succeeded)
                await AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, result.Completed, result.Branches)).ConfigureAwait(false);
            else
            {
                var reason = $"{result.FailureReason ?? "job failed"}; completed: [{string.Join(", ", result.Completed)}]";
                await AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(reason, result.Completed)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await AppendCancelledAsync(jobId, completed, shutdown).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Job {JobId} crashed", jobId);
            await AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed($"internal error: {ex.Message}", completed)).ConfigureAwait(false);
        }
    }

    /// <summary>Returns the validated plan, or null after writing plan.rejected and job.failed.</summary>
    private async Task<Plan?> PlanAsync(string jobId, JobCreated job, CancellationToken ct)
    {
        var lean = options.Value.Lead.Lean;
        var attempts = new List<LeadUsage>();
        string? previousError = null;

        for (var attempt = 1; attempt <= MaxPlanAttempts; attempt++)
        {
            await AppendAsync(jobId, JobEventTypes.PlanRequested, new PlanRequested(attempt, lead.Name, lean, previousError)).ConfigureAwait(false);

            LeadResult result;
            try
            {
                result = await lead.PlanAsync(
                    new LeadRequest(job.RepoPath, job.Prompt, job.AllowedWorkers, job.BuildCommand, previousError), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result = new LeadResult(null, $"lead failed: {ex.Message}", new LeadUsage(null, null, 0, null, lean));
            }
            attempts.Add(result.Usage);

            if (result.Plan is null)
            {
                previousError = result.Error ?? "the lead returned no plan";
                continue;
            }

            var validation = PlanValidator.Validate(result.Plan, job.AllowedWorkers);
            if (validation.IsValid && validation.Plan is { } valid)
            {
                await AppendAsync(jobId, JobEventTypes.PlanCreated,
                    new PlanCreated(attempt, valid, validation.AddedDependencies, attempts)).ConfigureAwait(false);
                return valid;
            }
            previousError = string.Join("; ", validation.Errors);
        }

        var reason = previousError ?? "no valid plan";
        await AppendAsync(jobId, JobEventTypes.PlanRejected, new PlanRejected(reason, attempts)).ConfigureAwait(false);
        await AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed($"plan rejected: {reason}", [])).ConfigureAwait(false);
        return null;
    }

    private Task AppendCancelledAsync(string jobId, IReadOnlyList<string> completed, CancellationToken shutdown) =>
        shutdown.IsCancellationRequested
            ? AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(ShutdownReason, completed))
            : AppendAsync(jobId, JobEventTypes.JobCancelled, new JobCancelled(CancelledReason, completed));

    // Job events are written even when the job is being cancelled.
    private Task AppendAsync<T>(string jobId, string type, T payload) =>
        store.AppendAsync(jobId, type, payload, new EventScope(jobId, null), CancellationToken.None);
}
