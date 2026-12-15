using System.Text.RegularExpressions;

namespace Capataz.Core.Verification;

/// <summary>
/// Narrows a test command to the tests the changed files can affect (the fast verification gate of a subtask). The
/// narrowed command is only a first gate: integration and repairs keep running the complete command. A filter that matches
/// no test still exits 0 (VSTest, <c>vitest related</c>), so a pass only counts when the output shows that a test ran
/// (<see cref="ShowsTestsRan"/>).
/// </summary>
public static partial class TestImpact
{
    private static readonly string[] JsExtensions = [".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".mts", ".cts"];

    [GeneratedRegex(@"\bdotnet\s+test\b", RegexOptions.IgnoreCase)]
    private static partial Regex DotnetTest();

    [GeneratedRegex(@"\bvitest\b(\s+run\b)?", RegexOptions.IgnoreCase)]
    private static partial Regex Vitest();

    [GeneratedRegex(@"\bpytest\b", RegexOptions.IgnoreCase)]
    private static partial Regex Pytest();

    // End of a command inside a compound line: the filter belongs to the test command, not to what comes after it.
    [GeneratedRegex(@"&&|\|\||;|\|")]
    private static partial Regex CommandSeparator();

    [GeneratedRegex(@"^[A-Za-z0-9_.]+$")]
    private static partial Regex SafeTypeName();

    [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]")]
    private static partial Regex AnsiCode();

    // VSTest's summary by its shape, since its words are translated: "Passed! - Failed: 0, Passed: 8, Skipped: 0, Total: 8, ...".
    [GeneratedRegex(@"!\s+[-\u2013]\s+(?:[^:,]+:\s*\d+,\s*){3}[^:,]+:\s*0*[1-9]\d*\b")]
    private static partial Regex VstestSummary();

    // "Total tests: 8" (verbose VSTest) and "Test summary: total: 8, ..." (terminal logger).
    [GeneratedRegex(@"^\s*(?:Total tests|Test summary: total):\s*0*[1-9]", RegexOptions.IgnoreCase)]
    private static partial Regex DotnetTotal();

    // "Tests  5 passed (5)" (vitest; its "Test Files" line does not count) and "== 5 passed in 0.12s ==" (pytest).
    [GeneratedRegex(@"^\s*(?:Tests\s|=+\s).*\b0*[1-9]\d* (?:passed|failed)\b")]
    private static partial Regex VitestOrPytestSummary();

    /// <summary>
    /// The command filtered to the changed files, or null when it cannot be narrowed safely (unknown runner, no usable
    /// file, a filter already there): null means "run the complete command".
    /// </summary>
    public static string? Narrow(string command, IReadOnlyList<string> changedFiles)
    {
        if (string.IsNullOrWhiteSpace(command) || changedFiles is null || changedFiles.Count == 0)
            return null;

        if (DotnetTest().IsMatch(command))
            return NarrowDotnet(command, changedFiles);
        if (Vitest().IsMatch(command))
            return NarrowVitest(command, changedFiles);
        if (Pytest().IsMatch(command))
            return NarrowPytest(command);
        return null;
    }

    /// <summary>
    /// True when <paramref name="line"/>, of the output of a narrowed command, is a summary that counts at least one test.
    /// An unknown format is false, which costs a complete run and never lets a gate pass without tests.
    /// </summary>
    public static bool ShowsTestsRan(string line)
    {
        // Same cap as FailureDigest: a summary is short, a huge line is not one.
        if (line.Length is 0 or >= 2000)
            return false;
        var text = AnsiCode().Replace(line, "");
        return VstestSummary().IsMatch(text) || DotnetTotal().IsMatch(text) || VitestOrPytestSummary().IsMatch(text);
    }

    private static string? NarrowDotnet(string command, IReadOnlyList<string> changedFiles)
    {
        // Two test commands in one line, or a filter the user already chose: not ours to narrow.
        if (DotnetTest().Matches(command).Count != 1 || command.Contains("--filter", StringComparison.OrdinalIgnoreCase))
            return null;

        var names = changedFiles
            .Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetFileNameWithoutExtension(f.Replace('\\', '/').Split('/')[^1]))
            .Where(n => n.Length > 0 && SafeTypeName().IsMatch(n))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (names.Count == 0)
            return null;

        var filter = $"--filter \"{string.Join('|', names.Select(n => "FullyQualifiedName~" + n))}\"";
        var start = DotnetTest().Match(command).Index;
        var separator = CommandSeparator().Match(command, start);
        if (!separator.Success)
            return $"{command.TrimEnd()} {filter}";

        var head = command[..separator.Index].TrimEnd();
        return $"{head} {filter} {command[separator.Index..]}";
    }

    private static string? NarrowVitest(string command, IReadOnlyList<string> changedFiles)
    {
        if (Regex.IsMatch(command, @"\bvitest\s+related\b", RegexOptions.IgnoreCase))
            return null;

        var files = changedFiles
            .Select(f => f.Replace('\\', '/'))
            .Where(f => JsExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .Select(Quote)
            .ToList();
        if (files.Count == 0)
            return null;

        var replacement = $"vitest related --run {string.Join(' ', files)}";
        return Vitest().Replace(command, replacement, 1);
    }

    // Only when pytest-testmon is detectable in the command itself (installed or enabled there) and not already on.
    private static string? NarrowPytest(string command)
    {
        if (!command.Contains("pytest-testmon", StringComparison.OrdinalIgnoreCase)
            && !command.Contains("-p testmon", StringComparison.OrdinalIgnoreCase))
            return null;
        if (command.Contains("--testmon", StringComparison.OrdinalIgnoreCase))
            return null;

        // Last `pytest` that is a command (not the package name in `pip install pytest-testmon`).
        var match = Regex.Matches(command, @"\bpytest\b(?!-)", RegexOptions.IgnoreCase).LastOrDefault();
        return match is null ? null : command.Insert(match.Index + match.Length, " --testmon");
    }

    private static string Quote(string path) =>
        path.Any(char.IsWhiteSpace) ? $"\"{path}\"" : path;
}
