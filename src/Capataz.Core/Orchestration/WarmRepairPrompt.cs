using System.Text;
using Capataz.Core.Workers;

namespace Capataz.Core.Orchestration;

/// <summary>The prompt that sends a failed check back to the worker that made the change, in the same worktree.</summary>
public static class WarmRepairPrompt
{
    private const int MaxTailLines = 60;

    /// <summary>What a worker that ended a change task without changing anything is told, in its own session.</summary>
    public static string NoChanges() =>
        WorkerPrompts.NoChangeNudge + "\n\n" + WorkerStatus.Instruction + "\n" + WorkerPrompts.EditOnly;

    /// <param name="originalPrompt">What the worker was asked to do.</param>
    /// <param name="failureTail">End of the check's output; at most the last 60 lines are sent.</param>
    /// <param name="resumed">The worker continues its conversation, so the request is not repeated.</param>
    public static string Build(string originalPrompt, IReadOnlyList<string> failureTail, bool resumed)
    {
        var sb = new StringBuilder();
        if (!resumed)
        {
            var request = originalPrompt.TrimEnd();
            if (request.EndsWith(WorkerPrompts.EditOnly, StringComparison.Ordinal))
                request = request[..^WorkerPrompts.EditOnly.Length].TrimEnd();
            sb.Append(request).Append("\n\n");
        }
        sb.Append("Your previous changes are in the working copy. This check failed:\n\n");
        foreach (var line in failureTail.TakeLast(MaxTailLines))
            sb.Append(line).Append('\n');
        sb.Append("\nFix only what the output shows.\n\n").Append(WorkerPrompts.EditOnly);
        return sb.ToString();
    }
}
