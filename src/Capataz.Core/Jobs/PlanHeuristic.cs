using System.Text.RegularExpressions;

namespace Capataz.Core.Jobs;

/// <summary>Decides whether a prompt is small enough to skip the planning call.</summary>
public static partial class PlanHeuristic
{
    private const int MaxChars = 300;
    private const int MaxFiles = 2;

    private static readonly string[] BroadWords =
    [
        // Stems, so every inflection matches (renomeie, refatore, migrating...).
        "renam", "renome", "refactor", "refator", "migrat", "migra",
        "todo o projeto", "whole project", "all files", "arquitetura", "architecture",
        "e depois", "and then", "também", "tambem", "also",
    ];

    [GeneratedRegex(@"^\s*(?:[-*•]|\d+[.)])\s+", RegexOptions.Multiline)]
    private static partial Regex ListMarker();

    [GeneratedRegex(@"[.!?]+\s+\S")]
    private static partial Regex SentenceBreak();

    [GeneratedRegex(@"(?<![\w.])[\w./\\-]*\w\.[A-Za-z][A-Za-z0-9]{0,5}\b(?![\w(])")]
    private static partial Regex FileRef();

    public static bool ShouldSkipPlan(string prompt, out string reason)
    {
        var text = (prompt ?? "").Trim();
        if (text.Length == 0)
        {
            reason = "empty prompt";
            return false;
        }

        if (text.Length > MaxChars)
        {
            reason = $"prompt has {text.Length} characters (> {MaxChars})";
            return false;
        }

        if (text.Contains('\n') || text.Contains('\r'))
        {
            reason = "prompt spans more than one line";
            return false;
        }

        if (ListMarker().IsMatch(text))
        {
            reason = "prompt has list markers";
            return false;
        }

        if (SentenceBreak().IsMatch(text))
        {
            reason = "prompt has more than one sentence";
            return false;
        }

        foreach (var word in BroadWords)
        {
            if (text.Contains(word, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"prompt mentions a broad change (\"{word}\")";
                return false;
            }
        }

        var files = FileRef().Matches(text).Select(m => m.Value.Trim('.', ',', ';', ':', '"', '\'', '`', '(', ')'))
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (files > MaxFiles)
        {
            reason = $"prompt cites {files} files (> {MaxFiles})";
            return false;
        }

        reason = "short single-action prompt with few files";
        return true;
    }
}
