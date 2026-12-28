using System.Text;
using System.Text.RegularExpressions;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Jobs;

/// <summary>One deliberate break: the token at <paramref name="Offset"/> of <paramref name="Path"/> and what takes its place.</summary>
public sealed record CodeMutant(string Path, int Offset, int Line, string Original, string Replacement);

/// <summary>
/// Checks that the tests of a change catch defects: breaks the code each new or edited test covers, one place at a time,
/// and runs the tests on each break. A break that no test notices survives.
/// </summary>
public sealed partial class TestStrengthChecker(WorktreeManager worktrees, JobVerifier verifier, DataPaths paths, ILogger? logger = null)
{
    private readonly GitClient _git = new();

    // Byte for byte both ways, so a break changes nothing but its token; the tokens are all ASCII.
    private static readonly Encoding Bytes = Encoding.Latin1;

    // Not ReadAllTextAsync: it sees a byte order mark, decodes by it and the mark and every accent are lost on the way back.
    internal static async Task<string> ReadSourceAsync(string path, CancellationToken ct) =>
        Bytes.GetString(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false));

    internal static Task WriteSourceAsync(string path, string content, CancellationToken ct) =>
        File.WriteAllBytesAsync(path, Bytes.GetBytes(content), ct);

    [GeneratedRegex(@"===|!==|(?<![<>=!])==(?!=)|!=(?!=)|(?<![<=])<=(?![=>])|(?<![->=])>=(?!=)|(?<=[ \t])<(?=[ \t])|(?<=[ \t])>(?=[ \t])|&&(?!=)|(?<![\w.$@])true(?![\w$])")]
    private static partial Regex BreakablePattern();

    [GeneratedRegex(@"error (CS|TS|MSB|NU)\d+|SyntaxError|Transform failed|Build FAILED|Build failed")]
    private static partial Regex CompileErrorPattern();

    public async Task<TestStrengthChecked> CheckAsync(
        string jobId, string repo, string baseCommit, string finalCommit, string testCommand, Func<string, bool> isTestFile,
        TestStrengthOptions options, CancellationToken ct)
    {
        var tried = 0;
        var caught = 0;
        var survivors = new List<string>();
        var worktree = paths.VerifyWorktree($"strength-{jobId[^Math.Min(8, jobId.Length)..]}");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (options.TimeoutSeconds > 0)
            budget.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));

        try
        {
            var testFiles = (await worktrees.ChangedFilesAsync(repo, baseCommit, finalCommit, budget.Token).ConfigureAwait(false))
                .Where(isTestFile).ToList();
            var tree = (await _git.RunCheckedAsync(repo, ["ls-tree", "-r", "--name-only", "-z", finalCommit], budget.Token).ConfigureAwait(false))
                .Split('\0', StringSplitOptions.RemoveEmptyEntries);
            var present = tree.ToHashSet(StringComparer.Ordinal);
            testFiles = testFiles.Where(present.Contains).ToList();
            if (testFiles.Count == 0)
                return Skipped("The change adds or edits no test file.");

            var pairs = PairSources(testFiles, tree, isTestFile);
            if (pairs.Count == 0)
                return Skipped("No test file has a single code file that matches its name.");

            if (Directory.Exists(worktree))
                await worktrees.RemoveWorktreeAsync(repo, worktree, CancellationToken.None).ConfigureAwait(false);
            await worktrees.CreateDetachedWorktreeAsync(repo, worktree, finalCommit, budget.Token).ConfigureAwait(false);

            var originals = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var source in pairs.Values.Distinct(StringComparer.Ordinal))
            {
                var file = new FileInfo(Path.Combine(worktree, source));
                // A link would write outside the worktree.
                if (file.Exists && file.LinkTarget is null)
                    originals[source] = await ReadSourceAsync(file.FullName, budget.Token).ConfigureAwait(false);
            }
            var mutants = SelectMutants([.. originals.Select(o => (o.Key, o.Value))], options.MaxMutants);
            if (mutants.Count == 0)
                return Skipped("The code under test has no comparison, && or true to break.");

            var focus = pairs.Keys.Order(StringComparer.Ordinal).ToArray();
            // Without this, a command that fails here for any other reason would count every break as caught.
            var baseline = await RunAsync(finalCommit).ConfigureAwait(false);
            if (!baseline.Passed)
                return new TestStrengthChecked(TestStrengthOutcomes.Error, 0, 0, [],
                    "The tests do not pass on the unchanged commit, so nothing was measured.");

            string? broken = null;
            foreach (var mutant in mutants)
            {
                if (broken is not null)
                    await WriteAsync(broken, originals[broken]).ConfigureAwait(false);
                broken = mutant.Path;
                var code = originals[mutant.Path];
                await WriteAsync(mutant.Path,
                    string.Concat(code.AsSpan(0, mutant.Offset), mutant.Replacement, code.AsSpan(mutant.Offset + mutant.Original.Length)))
                    .ConfigureAwait(false);
                var commit = await worktrees.CommitAllAsync(worktree, "capataz: deliberate break to check the tests", budget.Token)
                    .ConfigureAwait(false);
                if (commit is null)
                    continue;

                var run = await RunAsync(commit.Commit).ConfigureAwait(false);
                if (run.TimedOut || run.InstallFailed || (!run.Passed && CompileErrorPattern().IsMatch(string.Join('\n', run.OutputTail))))
                    continue;
                tried++;
                if (run.Passed)
                    survivors.Add($"{mutant.Path}:{mutant.Line}: {mutant.Original} -> {mutant.Replacement}");
                else
                    caught++;
            }

            return Measured(stopped: false);

            Task WriteAsync(string path, string content) =>
                WriteSourceAsync(Path.Combine(worktree, path), content, budget.Token);

            async Task<Verification.VerificationResult> RunAsync(string commit)
            {
                var result = await verifier.VerifyQuietAsync(jobId, repo, commit, testCommand, "strength", budget.Token, focusFiles: focus)
                    .ConfigureAwait(false);
                // A run cut short by the time limit says nothing about the tests.
                budget.Token.ThrowIfCancellationRequested();
                return result;
            }
        }
        catch (Exception) when (budget.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return Measured(stopped: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "Test strength check of job {JobId} failed", jobId);
            return new TestStrengthChecked(TestStrengthOutcomes.Error, tried, caught, survivors, $"The test strength check failed: {ex.Message}");
        }
        finally
        {
            try
            {
                await worktrees.RemoveWorktreeAsync(repo, worktree, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Could not remove the test strength worktree {Path}", worktree);
            }
        }

        static TestStrengthChecked Skipped(string message) => new(TestStrengthOutcomes.Skipped, 0, 0, [], message);

        TestStrengthChecked Measured(bool stopped)
        {
            var limit = stopped ? " The time limit stopped the check." : "";
            if (tried == 0)
                return new TestStrengthChecked(TestStrengthOutcomes.Error, 0, 0, [],
                    stopped ? "The time limit was reached before any break was measured."
                        : "No break could be measured: the broken code did not compile or the tests timed out.");
            return new TestStrengthChecked(
                survivors.Count == 0 ? TestStrengthOutcomes.Strong : TestStrengthOutcomes.Weak, tried, caught, survivors,
                $"The tests caught {caught} of {tried} deliberate breaks.{limit}");
        }
    }

    /// <summary>
    /// The code file each test file covers, by name (<c>FooTests.cs</c> is <c>Foo.cs</c>, <c>foo.test.ts</c> is
    /// <c>foo.ts</c> or <c>foo.tsx</c>). A test with no code file of that name, or with more than one, is left out.
    /// </summary>
    public static IReadOnlyDictionary<string, string> PairSources(
        IReadOnlyList<string> testFiles, IReadOnlyList<string> allFiles, Func<string, bool> isTestFile)
    {
        var code = allFiles.Where(f => !isTestFile(f)).ToLookup(f => Path.GetFileName(f), StringComparer.Ordinal);
        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var test in testFiles)
        {
            var found = SourceNames(Path.GetFileName(test)).SelectMany(name => code[name]).Take(2).ToList();
            if (found.Count == 1)
                pairs[test] = found[0];
        }
        return pairs;
    }

    private static string[] SourceNames(string testName)
    {
        foreach (var suffix in (string[])["Tests.cs", "Test.cs"])
        {
            if (testName.Length > suffix.Length && testName.EndsWith(suffix, StringComparison.Ordinal))
                return [testName[..^suffix.Length] + ".cs"];
        }
        foreach (var suffix in (string[])[".test.ts", ".test.tsx", ".spec.ts", ".spec.tsx"])
        {
            if (testName.Length > suffix.Length && testName.EndsWith(suffix, StringComparison.Ordinal))
                return [testName[..^suffix.Length] + ".ts", testName[..^suffix.Length] + ".tsx"];
        }
        return [];
    }

    /// <summary>
    /// Up to <paramref name="max"/> breaks outside comments and strings, shared in turns among the files and spread inside
    /// each one; the same input always gives the same list.
    /// </summary>
    public static IReadOnlyList<CodeMutant> SelectMutants(IReadOnlyList<(string Path, string Content)> files, int max)
    {
        var found = files.OrderBy(f => f.Path, StringComparer.Ordinal)
            .Select(f => Breakable(f.Path, f.Content))
            .Where(list => list.Count > 0)
            .ToList();
        var shares = new int[found.Count];
        for (var left = Math.Min(max, found.Sum(f => f.Count)); left > 0;)
        {
            for (var i = 0; i < found.Count && left > 0; i++)
            {
                if (shares[i] < found[i].Count)
                {
                    shares[i]++;
                    left--;
                }
            }
        }

        var picks = found.Select((list, i) => Enumerable.Range(0, shares[i])
            .Select(k => list[(int)((k + 0.5) * list.Count / shares[i])]).ToList()).ToList();
        // In turns too, so that a check cut by the time limit has looked at more than one file.
        var turns = picks.Count == 0 ? 0 : picks.Max(p => p.Count);
        return Enumerable.Range(0, turns)
            .SelectMany(k => picks.Where(p => k < p.Count).Select(p => p[k]))
            .ToList();
    }

    private static List<CodeMutant> Breakable(string path, string content)
    {
        var code = BlankCommentsAndStrings(content, path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase));
        var mutants = new List<CodeMutant>();
        var line = 1;
        var counted = 0;
        foreach (Match match in BreakablePattern().Matches(code))
        {
            line += code.AsSpan(counted, match.Index - counted).Count('\n');
            counted = match.Index;
            mutants.Add(new CodeMutant(path, match.Index, line, match.Value, match.Value switch
            {
                "===" => "!==",
                "!==" => "===",
                "==" => "!=",
                "!=" => "==",
                "<" => "<=",
                ">" => ">=",
                "<=" => "<",
                ">=" => ">",
                "&&" => "||",
                _ => "false",
            }));
        }
        return mutants;
    }

    /// <summary>The same text, position by position, with comments, literals and preprocessor lines turned into spaces.</summary>
    private static string BlankCommentsAndStrings(string text, bool csharp)
    {
        var code = text.ToCharArray();
        // The last thing that was code, which tells a JavaScript regular expression from a division.
        var last = '\0';
        var beforeLast = '\0';
        var i = 0;
        while (i < text.Length)
        {
            var end = SkipComment(text, i);
            if (end == i && csharp && text[i] == '#' && text.AsSpan(text.LastIndexOf('\n', i) + 1, i - text.LastIndexOf('\n', i) - 1).IsWhiteSpace())
                end = LineEnd(text, i);
            if (end > i)
            {
                Blank(i, end);
                i = end;
                continue;
            }

            end = SkipLiteral(text, i, csharp);
            if (end == i && !csharp && text[i] == '/' && (last is '\0' or '(' or ',' or '=' or ':' or '[' or '!' or '&' or '|' or '?' or '{' or ';'
                    || (last == '>' && beforeLast == '=')))
                end = SkipRegex(text, i);
            if (end > i)
            {
                Blank(i, end);
                i = end;
                (beforeLast, last) = (last, '"');
                continue;
            }

            if (!char.IsWhiteSpace(text[i]))
                (beforeLast, last) = (last, text[i]);
            i++;
        }
        return new string(code);

        void Blank(int from, int to)
        {
            for (var k = from; k < to; k++)
            {
                if (code[k] is not ('\n' or '\r'))
                    code[k] = ' ';
            }
        }
    }

    private static int LineEnd(string text, int from)
    {
        var end = text.IndexOf('\n', from);
        return end < 0 ? text.Length : end;
    }

    /// <summary>The index after the comment that starts at <paramref name="i"/>; <paramref name="i"/> when none does.</summary>
    private static int SkipComment(string text, int i)
    {
        if (text[i] != '/' || i + 1 >= text.Length)
            return i;
        if (text[i + 1] == '/')
            return LineEnd(text, i);
        if (text[i + 1] != '*')
            return i;
        var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
        return end < 0 ? text.Length : end + 2;
    }

    /// <summary>
    /// The index after the string or character literal that starts at <paramref name="i"/>, interpolations included;
    /// <paramref name="i"/> when none does, or when a quote is not closed on its line (an apostrophe in JSX text).
    /// </summary>
    private static int SkipLiteral(string text, int i, bool csharp)
    {
        var at = i;
        var verbatim = false;
        var interpolated = false;
        while (csharp && at < text.Length && text[at] is '$' or '@')
        {
            verbatim |= text[at] == '@';
            interpolated |= text[at] == '$';
            at++;
        }
        if (at >= text.Length)
            return i;
        var quote = text[at];
        if (quote != '"' && (at != i || (quote != '\'' && (csharp || quote != '`'))))
            return i;

        if (csharp && quote == '"')
        {
            var quotes = 1;
            while (at + quotes < text.Length && text[at + quotes] == '"')
                quotes++;
            if (quotes >= 3)
            {
                var close = text.IndexOf(new string('"', quotes), at + quotes, StringComparison.Ordinal);
                return close < 0 ? text.Length : close + quotes;
            }
        }

        var multiline = verbatim || quote == '`';
        for (var k = at + 1; k < text.Length; k++)
        {
            var c = text[k];
            var next = k + 1 < text.Length ? text[k + 1] : '\0';
            if (c == '\\' && !verbatim)
                k++;
            else if (c == quote)
            {
                if (!verbatim || next != '"')
                    return k + 1;
                k++;
            }
            else if (c == '\n' && !multiline)
                return i;
            else if (interpolated && c is '{' && next == '{')
                k++;
            else if (interpolated && c == '{')
                k = SkipHole(text, k, csharp) - 1;
            else if (quote == '`' && c == '$' && next == '{')
                k = SkipHole(text, k + 1, csharp) - 1;
        }
        return multiline ? text.Length : i;
    }

    /// <summary>The index after the brace that closes the interpolation opened at <paramref name="open"/>.</summary>
    private static int SkipHole(string text, int open, bool csharp)
    {
        var depth = 0;
        var i = open;
        while (i < text.Length)
        {
            var end = SkipComment(text, i);
            if (end == i)
                end = SkipLiteral(text, i, csharp);
            if (end > i)
            {
                i = end;
                continue;
            }
            if (text[i] == '{')
                depth++;
            else if (text[i] == '}' && --depth == 0)
                return i + 1;
            i++;
        }
        return text.Length;
    }

    private static int SkipRegex(string text, int i)
    {
        var inClass = false;
        for (var k = i + 1; k < text.Length && text[k] != '\n'; k++)
        {
            if (text[k] == '\\')
                k++;
            else if (text[k] == '[')
                inClass = true;
            else if (text[k] == ']')
                inClass = false;
            else if (text[k] == '/' && !inClass)
                return k + 1;
        }
        return i;
    }
}
