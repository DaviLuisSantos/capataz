using System.Text.RegularExpressions;

namespace Capataz.Core.Verification;

/// <summary>
/// Picks, out of the whole output of a build or test command, the lines that say what failed. The tail alone often holds
/// only a summary, while the compiler error or the failed assertion scrolled away long before.
/// </summary>
public static partial class FailureDigest
{
    public const string Header = "[failures found earlier in the output]";
    public const string Footer = "[end of the output]";

    [GeneratedRegex(
        @"\berror\s*(?:[A-Z]{1,6}\d+)?\s*:|^\s*(?:Failed|FAILED|FAIL|✗|×)\s|^\s*--- FAIL|Assert\.\w+\(\) Failure|AssertionError" +
        @"|^\s*(?:Expected|Actual|Error Message)\s*:|\b\w+(?:Exception|Error): |^E\s{2,}\S|panicked at|^npm ERR!|^\s*✘|\[FAIL\]",
        RegexOptions.CultureInvariant)]
    private static partial Regex FailurePattern();

    public static bool IsFailure(string line) =>
        line.Length is > 0 and < 2000 && FailurePattern().IsMatch(line);

    /// <summary>
    /// The first <paramref name="max"/> failure lines that are not already in <paramref name="tail"/>, between two
    /// markers, followed by the tail. Without such lines, the tail as it is.
    /// </summary>
    public static IReadOnlyList<string> Compose(IReadOnlyList<string> failures, IReadOnlyList<string> tail, int max)
    {
        if (max <= 0 || failures.Count == 0)
            return tail;
        var seen = new HashSet<string>(tail.Select(Key), StringComparer.Ordinal);
        var early = new List<string>();
        foreach (var line in failures)
        {
            if (early.Count >= max)
                break;
            if (seen.Add(Key(line)))
                early.Add(line);
        }
        return early.Count == 0 ? tail : [Header, .. early, Footer, .. tail];
    }

    private static string Key(string line) => line.Trim();
}
