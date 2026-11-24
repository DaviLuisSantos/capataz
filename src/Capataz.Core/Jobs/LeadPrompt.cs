using System.Text;

namespace Capataz.Core.Jobs;

public static class LeadPrompt
{
    public static string Build(LeadRequest request)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are the technical lead of a small team of coding agents. Inspect the repository in the current directory (read-only) and break the job below into subtasks. Do not edit anything.");
        sb.AppendLine();
        sb.AppendLine("Rules:");
        sb.AppendLine("- Use the SMALLEST number of subtasks that makes sense. If the job is small, return exactly ONE subtask.");
        sb.AppendLine("- Subtasks that can run in parallel must NOT touch the same files. If two subtasks need the same file, make one depend on the other via dependsOn.");
        sb.AppendLine("- \"files\" must list every file the subtask creates or edits (paths relative to the repository root, using forward slashes).");
        sb.AppendLine("- Each subtask needs a short unique id, a title, a self-contained description (the worker sees only its own subtask and the job prompt), and an acceptance criterion.");
        sb.AppendLine($"- Pick \"worker\" only from this list: {string.Join(", ", request.AllowedWorkers)}. The list is ordered from the cheapest to the most expensive worker; prefer the cheapest one that can do the subtask.");
        sb.AppendLine("- Workers only edit files. They do not run tests, builds or any command that compiles or executes the project; verification happens afterwards.");
        if (!string.IsNullOrWhiteSpace(request.BuildCommand))
            sb.AppendLine($"- For context, the project is built with: {request.BuildCommand}");
        sb.AppendLine("- Answer only with the JSON object that matches the required schema.");
        sb.AppendLine();
        sb.AppendLine("Job:");
        sb.AppendLine(request.Prompt);
        if (!string.IsNullOrWhiteSpace(request.PreviousError))
        {
            sb.AppendLine();
            sb.AppendLine("Your previous plan was rejected with this error. Fix it and answer again:");
            sb.AppendLine(request.PreviousError);
        }
        return sb.ToString();
    }
}
