using Capataz.Core.Events;
using Capataz.Core.Verification;

namespace Capataz.Core.Jobs;

/// <summary>The finished subtasks of a job on their way to the integration branch.</summary>
/// <param name="Completed">The ids of the subtasks being delivered.</param>
/// <param name="OriginalPrompt">The request with its issues and the earlier conversation, for the repairs and the critic.</param>
/// <param name="DefaultWorker">The worker a repair is attributed to when no single subtask is at fault.</param>
public sealed record JobDelivery(
    string JobId, JobCreated Job, IReadOnlyList<string> Completed, string OriginalPrompt, string DefaultWorker,
    string? Integrated = null);

/// <summary>The integration branch and its tip.</summary>
internal sealed record IntegratedCommit(string Branch, string Commit);

/// <summary>A test run of the job's test command already made on <paramref name="Commit"/>.</summary>
internal sealed record VerifiedCommit(string Commit, VerificationResult Result);
