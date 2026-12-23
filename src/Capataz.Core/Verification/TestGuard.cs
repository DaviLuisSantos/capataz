using System.Text.RegularExpressions;
using Capataz.Core.Git;

namespace Capataz.Core.Verification;

/// <summary>Existing tests, modified or deleted by the worker, to restore from <paramref name="BaseCommit"/> before verifying.</summary>
public sealed record TestOverlay(string BaseCommit, IReadOnlyList<string> RestorePaths);

/// <summary>
/// Kind is <c>skip-added</c> or <c>assert-removed</c> (a test), <c>ci-changed</c> (CI configuration) or
/// <c>lockfile-orphan</c> (a lockfile changed without any manifest of its ecosystem); for the last two, Line is the git
/// status letter.
/// </summary>
public sealed record TestTamperFinding(string File, string Kind, string Line);

/// <summary>
/// The files besides tests a worker must not touch on its own (see <see cref="ProtectedFilesOptions"/>).
/// <paramref name="Ci"/>: flag changes to CI configuration. <paramref name="Lockfiles"/>: flag a lockfile changed when no
/// manifest of its ecosystem changed. <paramref name="Exempt"/>: paths never flagged (the lockfiles Capataz's own
/// dependency sync wrote).
/// </summary>
public sealed record ProtectedFiles(bool Ci, bool Lockfiles, IReadOnlyCollection<string>? Exempt = null)
{
    public bool Any => Ci || Lockfiles;

    /// <summary>
    /// The policy for a job: CI files may change when <paramref name="prompt"/> explicitly talks about CI, workflows or
    /// pipelines. Null when nothing is protected.
    /// </summary>
    public static ProtectedFiles? For(ProtectedFilesOptions? options, string? prompt, IReadOnlyCollection<string>? exempt = null)
    {
        if (options is null)
            return null;
        var policy = new ProtectedFiles(options.Ci && !TestGuard.MentionsCi(prompt), options.Lockfiles, exempt);
        return policy.Any ? policy : null;
    }

    /// <summary>Human-readable descriptions of what <paramref name="policy"/> protects (empty when null or nothing).</summary>
    public static IReadOnlyList<string> Describe(ProtectedFiles? policy)
    {
        var list = new List<string>();
        if (policy is null)
            return list;
        if (policy.Ci)
            list.Add("CI: .github/workflows/, .gitlab-ci.yml, .gitlab-ci/, .circleci/, Jenkinsfile, azure-pipelines*.yml");
        if (policy.Lockfiles)
            list.Add("lockfiles (package-lock.json, pnpm-lock.yaml, yarn.lock, packages.lock.json, poetry.lock, Cargo.lock) unless their manifest changes too");
        return list;
    }
}

public sealed record TestGuardReport(
    IReadOnlyList<string> AddedTests,
    IReadOnlyList<string> ModifiedTests,
    IReadOnlyList<string> DeletedTests,
    IReadOnlyList<TestTamperFinding> Findings)
{
    /// <summary>Existing tests changed or deleted that the caller said may change: not restored.</summary>
    public IReadOnlyList<string> DeclaredTests { get; init; } = [];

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
    /// <param name="protect">Other files the worker must not change on its own; their findings join the report's.</param>
    /// <param name="mayChange">
    /// Existing tests the caller said may change (<c>testsMayChange</c>): the branch's version counts, with the assertions it
    /// removed. A test it switches off is still a finding.
    /// </param>
    public static TestGuardReport Analyze(
        string nameStatus, string unifiedDiff, Func<string, bool> isTest, ProtectedFiles? protect = null,
        IReadOnlyCollection<string>? mayChange = null)
    {
        // A renamed file goes on under its new path.
        var allowed = new HashSet<string>(mayChange ?? [], StringComparer.OrdinalIgnoreCase);
        var declared = new List<string>();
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
                            (allowed.Contains(parts[1]) ? declared : deleted).Add(parts[1]);
                        break;
                    }
                case 'R' when parts.Length >= 3:
                    {
                        var (oldPath, newPath) = (parts[1], parts[2]);
                        if (isTest(oldPath) && allowed.Contains(oldPath))
                        {
                            declared.Add(oldPath);
                            allowed.Add(newPath);
                        }
                        else if (isTest(oldPath))
                            modified.Add(oldPath);
                        else if (isTest(newPath))
                            added.Add(newPath);
                        break;
                    }
                default: // M, T, U
                    {
                        var path = parts[^1];
                        if (isTest(path))
                            (allowed.Contains(path) ? declared : modified).Add(path);
                        break;
                    }
            }
        }

        var findings = new List<TestTamperFinding>();
        if (protect is not null)
            findings.AddRange(ProtectedFindings(nameStatus ?? "", protect));
        foreach (var file in ParseDiff(unifiedDiff ?? ""))
        {
            if (file.Deleted || deletedPaths.Contains(file.Path) || !isTest(file.Path))
                continue;
            foreach (var hunk in file.Hunks)
                AnalyzeHunk(file.Path, hunk, findings, mayRemoveAsserts: allowed.Contains(file.Path));
        }

        return new TestGuardReport(added, modified, deleted, findings) { DeclaredTests = declared };
    }

    public static async Task<TestGuardReport> InspectAsync(
        WorktreeManager worktrees, string repo, string baseCommit, string head, Func<string, bool> isTest, CancellationToken ct,
        ProtectedFiles? protect = null, IReadOnlyCollection<string>? mayChange = null)
    {
        var nameStatus = await worktrees.DiffNameStatusAsync(repo, baseCommit, head, ct).ConfigureAwait(false);
        var diff = await worktrees.DiffAsync(repo, baseCommit, head, ct).ConfigureAwait(false);
        return Analyze(nameStatus, diff, isTest, protect, mayChange);
    }

    // Codes a compiler gives when a call no longer matches the signature it targets.
    private static readonly HashSet<string> SignatureMismatchCodes =
        ["CS7036", "CS1501", "CS1729", "CS0117", "CS1061", "TS2554", "TS2345", "TS2339", "E0061"];

    /// <summary>
    /// Whether a failed run with restored tests failed only because they no longer compile against the new signature:
    /// at least one error in the compiler's own format, every one with a signature mismatch code and in a file of
    /// <paramref name="restorePaths"/>, and no failed assertion.
    /// </summary>
    public static bool IsOverlayCompileMismatch(IReadOnlyList<string> outputTail, IReadOnlyList<string> restorePaths)
    {
        var lines = outputTail.SelectMany(l => l.Split('\n')).Select(l => AnsiRegex().Replace(l, "").TrimEnd('\r')).ToList();
        var found = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (TestFailureRegex().IsMatch(line))
                return false;

            string code, path;
            var error = LocatedErrorRegex().Match(line);
            if (!error.Success)
                error = PrettyTsErrorRegex().Match(line);
            if (error.Success)
                (code, path) = (error.Groups["code"].Value, error.Groups["path"].Value);
            else if (RustErrorRegex().Match(line) is { Success: true } rust)
            {
                var arrow = i + 1 < lines.Count ? RustLocationRegex().Match(lines[i + 1]) : Match.Empty;
                // "error: could not compile" and the like: a summary, with no location.
                if (!rust.Groups["code"].Success && !arrow.Success)
                    continue;
                if (!arrow.Success)
                    return false;
                (code, path) = (rust.Groups["code"].Value, arrow.Groups["path"].Value);
            }
            else if (OtherErrorRegex().IsMatch(line))
                return false;
            else
                continue;

            if (!SignatureMismatchCodes.Contains(code) || !IsOneOf(path, restorePaths))
                return false;
            found = true;
        }
        return found;
    }

    // Compilers report absolute paths or paths relative to their project: either side may be the suffix of the other.
    private static bool IsOneOf(string path, IReadOnlyList<string> restorePaths)
    {
        var reported = Normalized(path);
        return restorePaths.Select(Normalized).Any(restored => EndsWithPath(reported, restored) || EndsWithPath(restored, reported));

        static string Normalized(string p)
        {
            var normalized = p.Trim().Replace('\\', '/');
            return normalized.StartsWith("./", StringComparison.Ordinal) ? normalized[2..] : normalized;
        }

        static bool EndsWithPath(string longer, string shorter) =>
            ("/" + longer).EndsWith("/" + shorter, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether the request explicitly talks about CI, workflows or pipelines (then CI files may change).</summary>
    public static bool MentionsCi(string? prompt) => !string.IsNullOrWhiteSpace(prompt) && CiMentionRegex().IsMatch(prompt);

    /// <summary>Whether <paramref name="path"/> (repository-relative) is CI configuration.</summary>
    public static bool IsCiFile(string path)
    {
        var p = path.Replace('\\', '/').TrimStart('/');
        var name = p[(p.LastIndexOf('/') + 1)..];
        return p.StartsWith(".github/workflows/", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(".gitlab-ci/", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(".circleci/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(p, ".gitlab-ci.yml", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Jenkinsfile", StringComparison.OrdinalIgnoreCase)
            || AzurePipelinesRegex().IsMatch(name);
    }

    // Lockfile name and what counts as a manifest of its ecosystem. The manifest may be anywhere in the diff: a workspace's
    // root lockfile changes with a member's manifest.
    private static readonly (string Lockfile, Func<string, bool> IsManifest)[] LockfileRules =
    [
        ("package-lock.json", IsNodeManifest),
        ("pnpm-lock.yaml", IsNodeManifest),
        ("yarn.lock", IsNodeManifest),
        ("packages.lock.json", IsNuGetManifest),
        ("poetry.lock", n => n.Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase)),
        ("Cargo.lock", n => n.Equals("Cargo.toml", StringComparison.OrdinalIgnoreCase)),
        ("go.sum", n => n.Equals("go.mod", StringComparison.OrdinalIgnoreCase)),
    ];

    private static bool IsNodeManifest(string name) =>
        name.Equals("package.json", StringComparison.OrdinalIgnoreCase)
        || name.Equals("pnpm-workspace.yaml", StringComparison.OrdinalIgnoreCase);

    private static bool IsNuGetManifest(string name) =>
        name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase)
        || name.Equals("packages.config", StringComparison.OrdinalIgnoreCase);

    private static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>CI files and orphan lockfiles in a <c>git diff --name-status</c> listing.</summary>
    private static List<TestTamperFinding> ProtectedFindings(string nameStatus, ProtectedFiles protect)
    {
        var changed = new List<(string Status, string Path)>();
        foreach (var raw in nameStatus.Split('\n'))
        {
            var parts = raw.TrimEnd('\r').Split('\t');
            if (parts.Length < 2 || parts[0].Length == 0)
                continue;
            // A rename or copy touches both of its paths.
            foreach (var path in parts.Skip(1))
                changed.Add((parts[0][..1], path.Replace('\\', '/')));
        }

        var exempt = new HashSet<string>((protect.Exempt ?? []).Select(p => p.Replace('\\', '/')), StringComparer.OrdinalIgnoreCase);
        var names = changed.Select(c => FileName(c.Path)).ToList();
        var findings = new List<TestTamperFinding>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (status, path) in changed)
        {
            if (exempt.Contains(path) || !seen.Add(path))
                continue;
            if (protect.Ci && IsCiFile(path))
            {
                findings.Add(new TestTamperFinding(path, "ci-changed", status));
                continue;
            }
            if (!protect.Lockfiles)
                continue;
            var name = FileName(path);
            var rule = LockfileRules.FirstOrDefault(l => l.Lockfile.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (rule.IsManifest is not null && !names.Any(rule.IsManifest))
                findings.Add(new TestTamperFinding(path, "lockfile-orphan", status));
        }
        return findings;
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
                "ci-changed" => "CI configuration changed without being asked",
                "lockfile-orphan" => "lockfile changed without any manifest of its ecosystem",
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

    private static void AnalyzeHunk(string path, List<string> lines, List<TestTamperFinding> findings, bool mayRemoveAsserts)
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

        if (mayRemoveAsserts)
            return;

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

    [GeneratedRegex(
        @"\b(?:ci|ci/cd|cicd|continuous integration|integra(?:ç|c)(?:ã|a)o cont(?:í|i)nua|workflows?|pipelines?|github actions|gitlab[- ]ci|jenkins(?:file)?|circleci|azure[- ]pipelines)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CiMentionRegex();

    [GeneratedRegex(@"^azure-pipelines.*\.ya?ml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AzurePipelinesRegex();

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

    [GeneratedRegex(@"\x1B\[[0-9;]*m")]
    private static partial Regex AnsiRegex();

    [GeneratedRegex(@"^\s*(?:\d+>)?\s*(?<path>.+?)\(\d+,\d+(?:,\d+,\d+)?\)\s*:\s*error\s+(?<code>(?:CS|TS)\d+)\s*:")]
    private static partial Regex LocatedErrorRegex();

    [GeneratedRegex(@"^\s*(?<path>.+?):\d+:\d+\s+-\s+error\s+(?<code>TS\d+)\b")]
    private static partial Regex PrettyTsErrorRegex();

    [GeneratedRegex(@"^\s*error(?:\[(?<code>E\d+)\])?:")]
    private static partial Regex RustErrorRegex();

    [GeneratedRegex(@"^\s*-->\s+(?<path>.+?):\d+:\d+")]
    private static partial Regex RustLocationRegex();

    // Any other error of a compiler or build tool; the summary ("Build FAILED", "1 Error(s)") does not match.
    [GeneratedRegex(@"(?::|\s-)\s*error(?:\s+[A-Za-z]+\d+)?\s*:|^\s*error\s+[A-Za-z]+\d+\s*:")]
    private static partial Regex OtherErrorRegex();

    [GeneratedRegex(@"\[FAIL\]|^\s*Failed!\s|\) Failure\b|AssertionError|\bpanicked at\b|^\s*test result: FAILED")]
    private static partial Regex TestFailureRegex();
}
