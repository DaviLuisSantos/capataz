using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <summary>The request of a job as the lead, the workers and the repairs read it.</summary>
internal static class JobPrompts
{
    /// <summary>The job with the issues its request cites added to the prompt.</summary>
    internal static JobCreated WithIssues(JobCreated job) =>
        job.Issues is null ? job : job with { Prompt = $"{job.Prompt}\n\n{job.Issues}" };

    /// <summary>The job's prompt followed by the earlier conversation, for the lead and the integration repair.</summary>
    internal static string WithConversation(string prompt, string? context) =>
        string.IsNullOrWhiteSpace(context) ? prompt : $"{prompt}\n\n{SubtaskPrompt.ConversationBlock(context)}";
}
