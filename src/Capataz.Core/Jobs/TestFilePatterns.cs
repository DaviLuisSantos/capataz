using System.Text;
using System.Text.RegularExpressions;

namespace Capataz.Core.Jobs;

/// <summary>Glob patterns (<c>**</c>, <c>*</c>, <c>?</c>) that tell which changed files are tests.</summary>
public static class TestFilePatterns
{
    public static readonly IReadOnlyList<string> Defaults =
    [
        "**/*Tests.cs", "**/*Test.cs", "**/*.Tests/**", "**/tests/**", "**/test/**", "**/__tests__/**",
        "**/*.test.*", "**/*.spec.*", "**/test_*.py", "**/*_test.py", "**/*_test.go", "**/spec/**",
    ];

    /// <summary>A predicate over repository-relative paths; null or empty <paramref name="patterns"/> uses <see cref="Defaults"/>.</summary>
    public static Func<string, bool> Matcher(IReadOnlyList<string>? patterns)
    {
        var list = patterns is { Count: > 0 } ? patterns : Defaults;
        var regexes = list.Where(p => !string.IsNullOrWhiteSpace(p)).Select(ToRegex).ToList();
        return path =>
        {
            var normalized = path.Replace('\\', '/');
            while (normalized.StartsWith("./", StringComparison.Ordinal))
                normalized = normalized[2..];
            normalized = normalized.TrimStart('/');
            return regexes.Any(r => r.IsMatch(normalized));
        };
    }

    private static Regex ToRegex(string glob)
    {
        var pattern = glob.Replace('\\', '/').Trim();
        var sb = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
            {
                i++;
                if (i + 1 < pattern.Length && pattern[i + 1] == '/')
                {
                    i++;
                    sb.Append("(?:.*/)?");
                }
                else
                {
                    sb.Append(".*");
                }
            }
            else if (c == '*')
            {
                sb.Append("[^/]*");
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
