using System.Text.RegularExpressions;

namespace Capataz.Core.Git;

/// <summary>Git trailers (<c>Key: value</c> lines at the end of a commit message) that tie a commit to its task and subtask.</summary>
public static partial class CommitTrailers
{
    public const string Task = "Capataz-Task";
    public const string Subtask = "Capataz-Subtask";

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9-]*:\s+\S", RegexOptions.CultureInvariant)]
    private static partial Regex TrailerLine();

    public static string Append(string message, string taskId, string? subtaskId)
    {
        var body = (message ?? "").Replace("\r\n", "\n").TrimEnd();
        var trailers = $"{Task}: {taskId}" + (string.IsNullOrWhiteSpace(subtaskId) ? "" : $"\n{Subtask}: {subtaskId}");
        if (body.Length == 0)
            return trailers + "\n";

        // Joins an existing trailer block (the last paragraph, when it is not the only one) instead of opening another.
        var lastBreak = body.LastIndexOf("\n\n", StringComparison.Ordinal);
        var joins = lastBreak >= 0 && LastParagraph(body).All(l => TrailerLine().IsMatch(l));
        return body + (joins ? "\n" : "\n\n") + trailers + "\n";
    }

    public static (string? TaskId, string? SubtaskId) Parse(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return (null, null);

        string? task = null, subtask = null;
        foreach (var line in LastParagraph(message.Replace("\r\n", "\n").TrimEnd()))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (value.Length == 0)
                continue;
            if (key.Equals(Task, StringComparison.OrdinalIgnoreCase))
                task = value;
            else if (key.Equals(Subtask, StringComparison.OrdinalIgnoreCase))
                subtask = value;
        }
        return (task, subtask);
    }

    private static string[] LastParagraph(string body)
    {
        var lastBreak = body.LastIndexOf("\n\n", StringComparison.Ordinal);
        var paragraph = lastBreak >= 0 ? body[(lastBreak + 2)..] : body;
        return paragraph.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }
}
