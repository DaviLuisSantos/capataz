using System.Text.RegularExpressions;
using Capataz.Core.Git;

namespace Capataz.Core.Verification;

/// <summary>Existing tests, modified or deleted by the worker, to restore from <paramref name="BaseCommit"/> before verifying.</summary>
public sealed record TestOverlay(string BaseCommit, IReadOnlyList<string> RestorePaths);

/// <summary>Kind is <c>skip-added</c> or <c>assert-removed</c>.</summary>
public sealed record TestTamperFinding(string File, string Kind, string Line);

public sealed record TestGuardReport(
    IReadOnlyList<string> AddedTests,
    IReadOnlyList<string> ModifiedTests,
    IReadOnlyList<string> DeletedTests,
    IReadOnlyList<TestTamperFinding> Findings)
{
    public bool Tampered => Findings.Count > 0;

    public bool TouchesExistingTests => ModifiedTests.Count + DeletedTests.Count > 0;

    /// <summary>The existing tests to bring back from <paramref name="baseCommit"/>; null when there is nothing to restore.</summary>
    public TestOverlay? Overlay(string baseCommit)
    {
        if (!TouchesExistingTests)
            return null;
        return new TestOverlay(baseCommit, [.. ModifiedTests, .. DeletedTests]);
    }
}

/// <summary>Detects changes to existing tests (and tampering with them) in what a worker produced.</summary>
public static partial class TestGuard
{
    /// <summary>
    /// Reads <c>git diff --name-status -M</c> and the unified diff, looking only at files where <paramref name="isTest"/> is true.
    /// A renamed existing test counts as modified (reported under its old path, the one that exists in the base).
    /// </summary>
    public static TestGuardReport Analyze(string nameStatus, string unifiedDiff, Func<string, bool> isTest)
    {
        var added = new List<string>();
        var modified = new List<string>();
        var deleted = new List<string>();
        var deletedPaths = new HashSet<string>(StringComparer.Ordinal);

        foreach (var raw in (nameStatus ?? "").Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
                continue;
            var parts = line.Split('\t');
            if (parts.Length < 2 || parts[0].Length == 0)
                continue;

            switch (parts[0][0])
            {
                case 'A' or 'C':
                    {
                        var path = parts[^1];
                        if (isTest(path))
                            added.Add(path);
                        break;
                    }
                case 'D':
                    {
                        deletedPaths.Add(parts[1]);
                        if (isTest(parts[1]))
                            deleted.Add(parts[1]);
                        break;
                    }
                case 'R' when parts.Length >= 3:
                    {
                        var (oldPath, newPath) = (parts[1], parts[2]);
                        if (isTest(oldPath))
                            modified.Add(oldPath);
                        else if (isTest(newPath))
                            added.Add(newPath);
                        break;
                    }
                default: // M, T, U
                    {
                        var path = parts[^1];
                        if (isTest(path))
                            modified.Add(path);
                        break;
                    }
            }
        }

        var findings = new List<TestTamperFinding>();
        foreach (var file in ParseDiff(unifiedDiff ?? ""))
        {
            if (file.Deleted || deletedPaths.Contains(file.Path) || !isTest(file.Path))
                continue;
            foreach (var hunk in file.Hunks)
                AnalyzeHunk(file.Path, hunk, findings);
        }

        return new TestGuardReport(added, modified, deleted, findings);
    }

    public static async Task<TestGuardReport> InspectAsync(
        WorktreeManager worktrees, string repo, string baseCommit, string head, Func<string, bool> isTest, CancellationToken ct)
    {
        var nameStatus = await worktrees.DiffNameStatusAsync(repo, baseCommit, head, ct).ConfigureAwait(false);
        var diff = await worktrees.DiffAsync(repo, baseCommit, head, ct).ConfigureAwait(false);
        return Analyze(nameStatus, diff, isTest);
    }

    /// <summary>The readable reason; starts with <c>test tamper:</c>.</summary>
    public static string Describe(TestGuardReport r)
    {
        if (r.Findings.Count == 0)
            return "test tamper: none";

        var items = r.Findings.Select(f =>
        {
            var what = f.Kind switch
            {
                "skip-added" => "skip added",
                "assert-removed" => "assertion removed",
                _ => f.Kind,
            };
            var line = f.Line.Length > 120 ? f.Line[..120] + "…" : f.Line;
            return $"{f.File}: {what} ({line})";
        });
        return "test tamper: " + string.Join("; ", items);
    }

    private sealed class DiffFile(string path)
    {
        public string Path { get; set; } = path;
        public bool Deleted { get; set; }
        public List<List<string>> Hunks { get; } = [];
    }

    private static List<DiffFile> ParseDiff(string diff)
    {
        var files = new List<DiffFile>();
        DiffFile? file = null;
        List<string>? hunk = null;

        foreach (var raw in diff.Split('\n'))
        {
            var line = raw.TrimEnd('\r');

            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                var m = DiffHeaderRegex().Match(line);
                file = new DiffFile(m.Success ? m.Groups[1].Value : "");
                files.Add(file);
                hunk = null;
                continue;
            }
            if (file is null)
                continue;

            if (hunk is null)
            {
                // file header region (before the first @@ of this file)
                if (line.StartsWith("deleted file mode", StringComparison.Ordinal))
                    file.Deleted = true;
                else if (line.StartsWith("+++ b/", StringComparison.Ordinal))
                    file.Path = line[6..];
                else if (line.StartsWith("+++ /dev/null", StringComparison.Ordinal))
                    file.Deleted = true;
                else if (line.StartsWith("@@", StringComparison.Ordinal))
                {
                    hunk = [];
                    file.Hunks.Add(hunk);
                }
                continue;
            }

            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                hunk = [];
                file.Hunks.Add(hunk);
            }
            else if (line.Length > 0 && (line[0] == '+' || line[0] == '-'))
                hunk.Add(line);
        }

        return files;
    }

    private static void AnalyzeHunk(string path, List<string> lines, List<TestTamperFinding> findings)
    {
        var removed = new List<string>();
        var addedAsserts = new List<string>();

        foreach (var line in lines)
        {
            var text = line[1..];
            if (line[0] == '+')
            {
                if (IsSkipLine(text))
                    findings.Add(new TestTamperFinding(path, "skip-added", text.Trim()));
                else if (IsAssertLine(text))
                    addedAsserts.Add(Normalize(text));
            }
            else if (IsAssertLine(text) && !IsSkipLine(text))
                removed.Add(text);
        }

        // An assert that only moved inside the hunk has an identical "+" line; consume those first.
        var unmatched = new List<string>();
        foreach (var r in removed)
        {
            var idx = addedAsserts.IndexOf(Normalize(r));
            if (idx >= 0)
                addedAsserts.RemoveAt(idx);
            else
                unmatched.Add(r);
        }

        // An assert rewritten into another assert (different arguments) still counts as an equivalent.
        foreach (var r in unmatched)
        {
            if (addedAsserts.Count > 0)
                addedAsserts.RemoveAt(0);
            else
                findings.Add(new TestTamperFinding(path, "assert-removed", r.Trim()));
        }
    }

    private static string Normalize(string text) => WhitespaceRegex().Replace(text.Trim(), " ");

    private static bool IsSkipLine(string text) => SkipRegex().IsMatch(text);

    private static bool IsAssertLine(string text) => AssertRegex().IsMatch(text);

    [GeneratedRegex(@"^diff --git a/.+ b/(.+)$")]
    private static partial Regex DiffHeaderRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\bassert|Assert\.|\bexpect\(|Should|\.should")]
    private static partial Regex AssertRegex();

    [GeneratedRegex(
        @"\[(?:Fact|Theory)\s*\([^\]]*\bSkip\s*=" +
        @"|\[Ignore\b|\[Skip\b|\bAssert\.Skip" +
        @"|\b(?:it|describe|test)\.skip\b|\bxit\(|\bxdescribe\(" +
        @"|@pytest\.mark\.(?:skip|skipif|xfail)\b|\bpytest\.skip\(" +
        @"|@Disabled\b|\bt\.Skip(?:f|Now)?\(")]
    private static partial Regex SkipRegex();
}
