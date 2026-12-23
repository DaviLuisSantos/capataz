using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <summary>
/// Retries a failed no-plan job as a new job that goes through the lead. The new job never escalates again, and it
/// carries the failure reason and the tail of the output so the lead can plan around what went wrong.
/// When the workers were chosen by the router, the lead plans with the default ones instead, without model or effort.
/// </summary>
/// <remarks>The service is lazy because the job runner (which calls this) is part of the service's own dependency chain.</remarks>
public sealed class JobEscalator(Lazy<JobService> service) : IJobEscalator
{
    private const int MaxOutputLines = 30;

    public async Task<string?> EscalateAsync(
        string jobId, JobCreated job, string reason, IReadOnlyList<string> lastOutput, CancellationToken ct)
    {
        var failure = string.Join('\n', new[] { reason }.Concat(lastOutput.TakeLast(MaxOutputLines)));
        var next = job with
        {
            SkipPlan = false,
            EscalateOnFailure = false,
            EscalatedFrom = jobId,
            PriorFailure = failure,
            Origin = job.Origin,
            // The retry is planned by the lead: the caller's plan is the one that failed.
            Caller = job.Caller is { Plan: not null } spec ? spec with { Plan = null } : job.Caller,
        };
        if (job.Decision is { } decision)
        {
            // The routing call was already counted with the failed job.
            decision = decision with { Plan = true, Usage = null };
            if (decision.AutoWorkers)
            {
                var allowed = service.Value.DefaultWorkers;
                decision = decision with
                {
                    Worker = allowed.Contains(decision.Worker, StringComparer.OrdinalIgnoreCase) ? decision.Worker : allowed[0],
                    Model = null,
                    Effort = null,
                };
                next = next with { AllowedWorkers = allowed };
            }
            next = next with { Decision = decision };
        }
        var created = await service.Value.CreateFromAsync(next, ct).ConfigureAwait(false);
        return created.Id;
    }
}
