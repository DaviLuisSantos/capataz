using System.Text;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>Builds the worker prompt for one subtask of a job.</summary>
public static class SubtaskPrompt
{
    public static string Build(SubtaskRunRequest request)
    {
        if (request.Question)
            return BuildQuestion(request.JobPrompt);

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

    private static string BuildQuestion(string question)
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
        sb.Append(WorkerPrompts.ReadOnly);
        return sb.ToString();
    }
}
