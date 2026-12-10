using System.Security.Cryptography;
using System.Text;

namespace Capataz.Core.Verification;

/// <summary>
/// Optional rewriting of .NET verification commands (issue #42): one explicit <c>dotnet restore</c> per set of restore
/// inputs, then the build/test with <c>--no-restore</c>, and a per-slot MSBuild <c>ArtifactsPath</c>.
/// </summary>
/// <remarks>
/// Only a command made entirely of <c>dotnet build</c> / <c>dotnet test</c> invocations joined by <c>&amp;&amp;</c> is
/// recognized, and only when none of its options changes what a restore produces (runtime, properties, sources, response
/// files...) and nothing in it is shell syntax beyond the <c>&amp;&amp;</c> (pipes, redirects, variables, subshells).
/// Anything else is run exactly as given.
/// </remarks>
public static class DotnetVerify
{
    /// <summary>Folder, inside a pool slot, that holds the slot's MSBuild artifacts (dot-prefixed: no SDK glob sees it).</summary>
    public const string ArtifactsFolder = ".capataz-artifacts";

    private const string StampFile = "dotnet-restore.sha256";

    /// <summary>The rewritten command and the restores to run before it (empty when the restore is left to the build).</summary>
    public sealed record Plan(string Command, IReadOnlyList<string> RestoreCommands);

    private static readonly HashSet<string> Verbs = new(StringComparer.OrdinalIgnoreCase) { "build", "test" };

    // Options that take the next token as their value.
    private static readonly HashSet<string> ValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "-c", "--configuration", "-f", "--framework", "--filter", "-l", "--logger", "-o", "--output",
        "-v", "--verbosity", "--results-directory", "-d", "--diag", "--collect", "--blame-hang-timeout",
        "--blame-crash-dump-type", "--blame-hang-dump-type", "--version-suffix", "-e", "--environment",
    };

    // Options without a value.
    private static readonly HashSet<string> FlagOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--nologo", "--no-build", "--no-dependencies", "--no-incremental", "--blame", "--blame-crash",
        "--blame-hang", "--list-tests", "-t", "--force", "-tl", "-bl", "-m", "--disable-build-servers",
    };

    // Options that change what the restore resolves or where it writes: their presence leaves the command untouched.
    private static readonly string[] RestoreAffecting =
    [
        "-p", "/p", "-property", "/property", "--property", "-rp", "/rp", "-restoreproperty", "/restoreproperty",
        "-restore", "/restore", "-r", "--runtime", "--os", "-a", "--arch", "--ucr", "--use-current-runtime",
        "--sc", "--self-contained", "--no-self-contained", "-s", "--source", "--settings", "--configfile",
        "--packages", "--interactive", "--artifacts-path", "--no-restore", "--test-adapter-path",
    ];

    /// <summary>
    /// The plan for <paramref name="command"/>, or null when it is not a recognized .NET command (it then runs untouched)
    /// or neither option is on. <paramref name="artifactsPath"/> null = no <c>ArtifactsPath</c>.
    /// </summary>
    public static Plan? Rewrite(string command, bool sharedRestore, string? artifactsPath)
    {
        if (!sharedRestore && artifactsPath is null)
            return null;
        var segments = Parse(command);
        if (segments is null)
            return null;

        var extra = new List<string>();
        if (sharedRestore)
            extra.Add("--no-restore");
        var property = artifactsPath is null ? null : ArtifactsProperty(artifactsPath);
        if (property is not null)
            extra.Add(property);

        var rewritten = string.Join(" && ", segments.Select(s =>
            string.Join(' ', new[] { s.Tokens[0], s.Tokens[1] }.Concat(extra).Concat(s.Tokens.Skip(2)))));

        var restores = new List<string>();
        if (sharedRestore)
        {
            foreach (var target in segments.Select(s => s.Target).Distinct(StringComparer.Ordinal))
            {
                var parts = new List<string> { "dotnet", "restore" };
                if (target is not null)
                    parts.Add(target);
                if (property is not null)
                    parts.Add(property);
                restores.Add(string.Join(' ', parts));
            }
        }
        return new Plan(rewritten, restores);
    }

    /// <summary>The slot's artifacts folder.</summary>
    public static string ArtifactsPathFor(string slot) => Path.Combine(slot, ArtifactsFolder);

    private static string ArtifactsProperty(string path) =>
        $"\"-p:ArtifactsPath={Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)}\"";

    private sealed record Segment(string[] Tokens, string? Target);

    private static List<Segment>? Parse(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;
        // Characters a shell would act on even inside double quotes.
        if (command.IndexOfAny(['%', '$', '`', '!', '^', '\n', '\r']) >= 0)
            return null;

        var segments = new List<Segment>();
        foreach (var raw in SplitAnd(command))
        {
            if (raw is null)
                return null;
            var tokens = Tokenize(raw);
            if (tokens is null || tokens.Count < 2
                || !string.Equals(tokens[0], "dotnet", StringComparison.OrdinalIgnoreCase)
                || !Verbs.Contains(tokens[1]))
                return null;

            string? target = null;
            for (var i = 2; i < tokens.Count; i++)
            {
                var t = tokens[i];
                if (t == "--")
                    break; // Run settings for the test host: passed through, never parsed.
                if (t.StartsWith('@') || IsRestoreAffecting(t))
                    return null;
                if (t.StartsWith('-') || t.StartsWith('/') && t.Contains(':') && !t.Contains('.'))
                {
                    var name = t.Split(':', '=')[0];
                    var inline = name.Length < t.Length;
                    if (ValueOptions.Contains(name))
                    {
                        if (!inline)
                            i++;
                        if (i >= tokens.Count)
                            return null;
                        continue;
                    }
                    if (FlagOptions.Contains(name) || (inline && name.StartsWith('-') && !name.StartsWith("--")))
                        continue; // Known flag, or an MSBuild switch with its value (-v:m, -tl:off, -m:4...).
                    return null;
                }
                if (target is not null)
                    return null;
                target = t;
            }
            segments.Add(new Segment([.. tokens], target));
        }
        return segments.Count == 0 ? null : segments;
    }

    private static bool IsRestoreAffecting(string token)
    {
        var name = token.Split(':', '=')[0];
        return RestoreAffecting.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Splits on <c>&amp;&amp;</c> outside double quotes; a null item = other shell syntax (not recognized).</summary>
    private static IEnumerable<string?> SplitAnd(string command)
    {
        var current = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (c == '"')
                quoted = !quoted;
            else if (!quoted && c == '&' && i + 1 < command.Length && command[i + 1] == '&')
            {
                yield return current.ToString();
                current.Clear();
                i++;
                continue;
            }
            else if (!quoted && "|;<>()&'*?[]{}#".Contains(c))
            {
                yield return null;
                yield break;
            }
            current.Append(c);
        }
        yield return quoted ? null : current.ToString();
    }

    /// <summary>Whitespace-separated tokens; double-quoted parts stay in their token with their quotes.</summary>
    private static List<string>? Tokenize(string segment)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        foreach (var c in segment)
        {
            if (c == '"')
                quoted = !quoted;
            if (!quoted && char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                    tokens.Add(current.ToString());
                current.Clear();
                continue;
            }
            current.Append(c);
        }
        if (quoted)
            return null;
        if (current.Length > 0)
            tokens.Add(current.ToString());
        return tokens;
    }

    /// <summary>
    /// SHA-256 of what a restore depends on: the restore commands, every project, props, targets, solution and
    /// response file, <c>global.json</c>, <c>nuget.config</c> and <c>packages.lock.json</c> of the worktree (outside
    /// <c>bin</c>, <c>obj</c>, <c>node_modules</c> and dot-folders), and the installed SDK versions.
    /// </summary>
    public static string Fingerprint(string worktree, IReadOnlyList<string> restoreCommands)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var c in restoreCommands)
            sha.AppendData(Encoding.UTF8.GetBytes(c + "\n"));
        foreach (var file in RestoreInputs(worktree))
        {
            sha.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(worktree, file).Replace('\\', '/') + "\n"));
            sha.AppendData(File.ReadAllBytes(file));
        }
        foreach (var sdk in InstalledSdks())
            sha.AppendData(Encoding.UTF8.GetBytes("sdk:" + sdk + "\n"));
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private static readonly HashSet<string> InputExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".csproj", ".fsproj", ".vbproj", ".proj", ".props", ".targets", ".sln", ".slnx", ".slnf", ".rsp",
    };

    private static readonly HashSet<string> InputNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "global.json", "nuget.config", "packages.lock.json",
    };

    private static IEnumerable<string> RestoreInputs(string worktree)
    {
        var found = new List<string>();
        var pending = new Stack<string>();
        pending.Push(worktree);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(file);
                if (InputNames.Contains(name) || InputExtensions.Contains(Path.GetExtension(name)))
                    found.Add(file);
            }
            foreach (var child in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(child);
                if (name.StartsWith('.') || name.Equals("bin", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("obj", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
                    continue;
                pending.Push(child);
            }
        }
        found.Sort(StringComparer.Ordinal);
        return found;
    }

    /// <summary>SDK folders of the <c>dotnet</c> on PATH (best effort): an SDK update restores again.</summary>
    private static IEnumerable<string> InstalledSdks()
    {
        try
        {
            var exe = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
            foreach (var dir in (System.Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                if (dir.Length == 0 || !File.Exists(Path.Combine(dir, exe)))
                    continue;
                var sdk = Path.Combine(dir, "sdk");
                return Directory.Exists(sdk)
                    ? Directory.EnumerateDirectories(sdk).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToList()
                    : [];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
        return [];
    }

    private static string StampPath(string worktree) => Path.Combine(worktree, DependencyInstall.StampFolder, StampFile);

    /// <summary>
    /// True when this persistent worktree was restored by the same commands from the same restore inputs (and, with an
    /// artifacts folder, that folder still holds the restore output): the restore can be skipped.
    /// </summary>
    public static bool IsRestoreUpToDate(string worktree, IReadOnlyList<string> restoreCommands, string? artifactsPath)
    {
        try
        {
            var stamp = StampPath(worktree);
            return File.Exists(stamp)
                && (artifactsPath is null || Directory.Exists(Path.Combine(artifactsPath, "obj")))
                && string.Equals(File.ReadAllText(stamp).Trim(), Fingerprint(worktree, restoreCommands), StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Records that the restore ran from the current inputs.</summary>
    public static void WriteRestoreStamp(string worktree, IReadOnlyList<string> restoreCommands)
    {
        var stamp = StampPath(worktree);
        Directory.CreateDirectory(Path.GetDirectoryName(stamp)!);
        File.WriteAllText(stamp, Fingerprint(worktree, restoreCommands));
    }

    /// <summary>Forgets the stamp before a restore runs, so a failed one never leaves the old one behind.</summary>
    public static void ClearRestoreStamp(string worktree)
    {
        try
        {
            File.Delete(StampPath(worktree));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
