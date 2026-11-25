using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <summary>Creates a new job (planned by the lead) after a job created without planning failed.</summary>
public interface IJobEscalator
{
    /// <summary>Returns the id of the new job, or null when escalation did not happen.</summary>
    Task<string?> EscalateAsync(string jobId, JobCreated job, string reason, IReadOnlyList<string> lastOutput, CancellationToken ct);
}
