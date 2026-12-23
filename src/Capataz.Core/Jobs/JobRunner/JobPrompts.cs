using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <summary>The request of a job as the lead, the workers and the repairs read it.</summary>
internal static class JobPrompts
{
    /// <summary>The job with the issues its request cites added to the prompt.</summary>
    internal static JobCreated WithIssues(JobCreated job) =>
        job.Issues is null ? job : job with { Prompt = $"{job.Prompt}\n\n{job.Issues}" };

    /// <summary><see cref="WithIssues"/>, with the existing tests the caller said may change.</summary>
    internal static JobCreated ForWorkers(JobCreated job)
    {
        var work = WithIssues(job);
        if (job.TestsMayChange is not { Count: > 0 } tests)
            return work;
        var note = "## Existing tests that may change\n"
            + string.Concat(tests.Select(t => $"- {t}\n"))
            + "Make them assert what the request asks for. Every other existing test is verified in its original version, and a test "
            + "that is skipped is refused.";
        if (job.TestBase is not null)
            note += " An earlier job may have changed them already: if nothing is left to do, change no file and say why; that work is verified again.";
        return work with { Prompt = $"{work.Prompt}\n\n{note}" };
    }

    /// <summary>The job's prompt followed by the earlier conversation, for the lead and the integration repair.</summary>
    internal static string WithConversation(string prompt, string? context) =>
        string.IsNullOrWhiteSpace(context) ? prompt : $"{prompt}\n\n{SubtaskPrompt.ConversationBlock(context)}";
}
