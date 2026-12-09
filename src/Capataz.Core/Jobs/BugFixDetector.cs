using System.Text.RegularExpressions;

namespace Capataz.Core.Jobs;

/// <summary>Tells whether a request asks for a bug fix, which is when a reproduction test is worth checking.</summary>
public static partial class BugFixDetector
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    [GeneratedRegex(@"\b(typo|typos|ortografia|lint\w*|format\w*|warnings?|readme|docs?|document\w*)\b", Options)]
    private static partial Regex NotBug();

    [GeneratedRegex(@"\b(fix|fixes|fixed|hotfix|corrig\w*|consert\w*)\b", Options)]
    private static partial Regex FixWord();

    [GeneratedRegex(@"\b(bug|bugs|crash\w*|regress\w*|quebra|quebrou|quebrado|falha|falhas|erro|erros|exception|excecao|excecoes|nao funciona|broken|not working)\b", Options)]
    private static partial Regex DefectWord();

    [GeneratedRegex(@"\b(resolv\w*|resolve\w*|solve\w*|repair\w*|arrum\w*|ajust\w*|trat\w*|evit\w*|prevent\w*|stop|handle|patch\w*|debug\w*|investig\w*|trocar|troque|change|make|deixar|deixe|faca|fazer|stops?)\b", Options)]
    private static partial Regex ChangeVerb();

    [GeneratedRegex(@"^\s*Labels:.*\bbug\b", Options | RegexOptions.Multiline)]
    private static partial Regex BugLabel();

    public static bool IsBugFix(string prompt, string? issues)
    {
        if (!string.IsNullOrEmpty(issues) && BugLabel().IsMatch(issues))
            return true;

        var text = PlainText.Fold(prompt ?? "");
        if (NotBug().IsMatch(text))
            return false;
        if (FixWord().IsMatch(text))
            return true;
        return DefectWord().IsMatch(text) && ChangeVerb().IsMatch(text);
    }
}
