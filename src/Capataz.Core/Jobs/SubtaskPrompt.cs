using System.Text;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>Builds the worker prompt for one subtask of a job.</summary>
public static class SubtaskPrompt
{
    public static string Build(SubtaskRunRequest request)
    {
        if (request.Question)
            return BuildQuestion(request.JobPrompt, request.RepoMap);

        var s = request.Subtask;
        var sb = new StringBuilder();
        sb.AppendLine("You are implementing one subtask of a larger job. Other subtasks are handled separately; do only this one.");
        sb.AppendLine();
        sb.AppendLine("## Overall job (context only)");
        sb.AppendLine(request.JobPrompt.Trim());
        sb.AppendLine();
        sb.AppendLine($"## Your subtask: {s.Title}");
        sb.AppendLine(s.Description.Trim());
        if (s.Files.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Files to create or edit");
            foreach (var file in s.Files)
                sb.AppendLine($"- {file}");
        }
        sb.AppendLine();
        sb.AppendLine("## Acceptance criteria");
        sb.AppendLine(s.Acceptance.Trim());
        sb.AppendLine();
        sb.Append(WorkerPrompts.EditOnly);
        return sb.ToString();
    }

    private static string BuildQuestion(string question, string? repoMap)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Answer the question below about the code in this repository.");
        sb.AppendLine();
        sb.AppendLine("## Question");
        sb.AppendLine(question.Trim());
        sb.AppendLine();
        sb.AppendLine("## Answer format");
        sb.AppendLine("Reply directly, in markdown, in the same language as the question. Cite file:line when useful.");
        sb.AppendLine();
        sb.AppendLine("## How to work");
        sb.AppendLine("- Read and search with your file tools (read, grep, glob). Use the shell only for what they cannot do, such as git history or counts over many files.");
        sb.AppendLine("- Call independent tools together in the same step, for example read several files at once.");
        var hasMap = !string.IsNullOrWhiteSpace(repoMap);
        if (hasMap)
            sb.AppendLine("- Start from the repository map below and do not list folders it already shows.");
        sb.AppendLine();
        if (hasMap)
        {
            sb.AppendLine("## Repository map");
            sb.AppendLine(repoMap);
            sb.AppendLine();
        }
        sb.Append(WorkerPrompts.ReadOnly);
        return sb.ToString();
    }
}
