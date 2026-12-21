using System.Text.RegularExpressions;

namespace Capataz.Core.Jobs;

/// <summary>
/// A question is often answered in a temporary worktree, and the worker cites the files by their path there. Whoever reads
/// the answer needs the path in the repository: the worktree is not theirs and may be gone.
/// </summary>
public static class AnswerPaths
{
    /// <summary>The answer with every path under one of <paramref name="worktrees"/> pointing into the repository.</summary>
    public static string? InRepo(string? answer, IEnumerable<string> worktrees, string repoPath)
    {
        if (string.IsNullOrEmpty(answer) || string.IsNullOrWhiteSpace(repoPath))
            return answer;
        var repo = repoPath.TrimEnd('\\', '/');
        foreach (var worktree in worktrees.Select(w => w.TrimEnd('\\', '/')).Where(w => w.Length > 0).Distinct())
        {
            // File URLs first: there the repository path has to be escaped.
            answer = Replace(answer, $"(?:{Regex.Escape(Url(worktree))}|{Regex.Escape(RawUrl(worktree))})", Url(repo));
            answer = Replace(answer, Regex.Escape(Slashes(worktree)), Slashes(repo));
            answer = Replace(answer, Regex.Escape(worktree), repo);
        }
        return answer;
    }

    // Not followed by more of a name, so a folder that only starts with the worktree's path is left alone.
    private static string Replace(string text, string pattern, string replacement) =>
        Regex.Replace(text, pattern + @"(?![\w-])", _ => replacement, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string Slashes(string path) => path.Replace('\\', '/');

    private static string RawUrl(string path) => "file:///" + Slashes(path).TrimStart('/');

    private static string Url(string path) =>
        "file:///" + string.Join('/', Slashes(path).TrimStart('/').Split('/').Select(Uri.EscapeDataString)).Replace("%3A", ":");
}
