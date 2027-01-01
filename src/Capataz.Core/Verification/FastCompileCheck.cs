using System.Text.RegularExpressions;
using Capataz.Core.Processes;

namespace Capataz.Core.Verification;

/// <param name="Passed">Nothing it could check failed to compile.</param>
/// <param name="Diagnostics">The errors, and the end of the output; empty when it passed.</param>
/// <param name="Tool">The command that ran; <c>none</c> when nothing that changed compiles.</param>
public sealed record CompileCheckResult(bool Passed, IReadOnlyList<string> Diagnostics, string Tool);

/// <summary>
/// Compiles only what the changed files belong to, while the worker still has the task in its session. It never runs a test
/// and never writes in the worktree of the worker: the <see cref="Verifier"/> builds a commit in a worktree of its own.
/// </summary>
public static partial class FastCompileCheck
{
    /// <summary>
    /// The check command of a task whose job has none to derive one from: which one runs is only known from the files the
    /// worker changed (<see cref="CommandFor"/>).
    /// </summary>
    public const string FromChanges = "capataz:compile-changed";

    /// <summary>Name of the check of <see cref="CheckCoreLayerRules"/> in what goes back to the worker.</summary>
    public const string LayerRules = "layer rules of tests/Capataz.Tests/ArchitectureTests.cs";

    public const string None = "none";

    private const int MaxTargets = 3;

    /// <summary>
    /// <c>dotnet build</c> of the project of the changed C# files and <c>tsc --noEmit</c> of the folder of the changed
    /// TypeScript ones; null when no changed file has either.
    /// </summary>
    public static string? CommandFor(string worktreePath, IReadOnlyList<string> changedFiles)
    {
        var commands = new List<string>();
        var projects = Nearest(worktreePath, changedFiles, [".cs"], "*.csproj");
        if (projects.Count > MaxTargets && RootSolution(worktreePath) is { } solution)
            projects = [solution];
        commands.AddRange(projects.Take(MaxTargets).Select(p => $"dotnet build \"{p}\" --nologo"));
        // --no-install: without the TypeScript of the repository, npx would download one that is not its own.
        commands.AddRange(Nearest(worktreePath, changedFiles, [".ts", ".tsx"], "tsconfig.json").Take(MaxTargets)
            .Select(p => $"npx --no-install tsc --noEmit -p \"{p}\""));
        return commands.Count == 0 ? null : string.Join(" && ", commands);
    }

    /// <summary>Compiles <paramref name="commit"/>, whose files are those of <paramref name="worktreePath"/>.</summary>
    /// <param name="command">What to run; null derives it from the changed files.</param>
    public static async Task<CompileCheckResult> RunAsync(
        Verifier verifier, string repoPath, string commit, string worktreePath, string verifyPath,
        IReadOnlyList<string> changedFiles, string? command, TimeSpan timeout, CancellationToken ct)
    {
        var rules = CheckCoreLayerRules(worktreePath, changedFiles);
        command ??= CommandFor(worktreePath, changedFiles);
        if (command is null)
            return new CompileCheckResult(rules.Count == 0, rules, rules.Count == 0 ? None : LayerRules);
        var result = await verifier.VerifyAsync(
            repoPath, commit, verifyPath, command, timeout, _ => ValueTask.CompletedTask, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var failed = SaysTheCodeIsWrong(result);
        return new CompileCheckResult(!failed && rules.Count == 0, failed ? [.. rules, .. result.OutputTail] : rules, command);
    }

    /// <summary>
    /// Whether a derived command failed because of the code. A missing tool, a restore that failed or a timeout is not
    /// something the worker can fix.
    /// </summary>
    public static bool SaysTheCodeIsWrong(VerificationResult result) =>
        result is { Passed: false, TimedOut: false, Cancelled: false, InstallFailed: false } && result.OutputTail.Any(l => CompileError().IsMatch(l));

    /// <summary>
    /// The references between Core areas that the architecture test of Capataz refuses, read from the test itself so there is
    /// one list. Empty in any other repository.
    /// </summary>
    public static IReadOnlyList<string> CheckCoreLayerRules(string worktreePath, IReadOnlyList<string> changedFiles)
    {
        const string core = "src/Capataz.Core/";
        var test = Path.Combine(worktreePath, "tests", "Capataz.Tests", "ArchitectureTests.cs");
        var files = changedFiles.Select(f => f.Replace('\\', '/'))
            .Where(f => f.StartsWith(core, StringComparison.Ordinal) && f.EndsWith(".cs", StringComparison.Ordinal)).ToList();
        if (files.Count == 0 || !File.Exists(test))
            return [];
        var found = new List<string>();
        try
        {
            var rules = InlineData().Matches(File.ReadAllText(test))
                .Select(m => QuotedText().Matches(m.Groups[1].Value).Select(q => q.Groups[1].Value).ToArray())
                .Where(r => r.Length > 1)
                .GroupBy(r => r[0]).ToDictionary(g => g.Key, g => g.SelectMany(r => r[1..]).ToArray());
            foreach (var file in files)
            {
                var path = Path.Combine(worktreePath, file);
                if (!rules.TryGetValue(file[core.Length..].Split('/')[0], out var forbidden) || !File.Exists(path))
                    continue;
                var reference = new Regex($@"(?:Capataz\.Core|(?<![\w.])Core)\.(?:{string.Join('|', forbidden.Select(Regex.Escape))})\b");
                var number = 0;
                foreach (var line in File.ReadLines(path))
                {
                    number++;
                    if (reference.IsMatch(Comment().Replace(line, "")))
                        found.Add($"{file}({number}): error LAYER: {file[core.Length..].Split('/')[0]} must not depend on {string.Join(", ", forbidden)}: {line.Trim()}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only an early notice: the test itself decides.
            return [];
        }
        return found;
    }

    /// <summary>The closest <paramref name="pattern"/> above each changed file, relative, once each.</summary>
    private static IReadOnlyList<string> Nearest(
        string root, IReadOnlyList<string> files, IReadOnlyList<string> extensions, string pattern)
    {
        var found = new List<string>();
        foreach (var file in files.Where(f => extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)))
        {
            for (var folder = Path.GetDirectoryName(file); folder is not null; folder = Path.GetDirectoryName(folder))
            {
                var full = Path.Combine(root, folder);
                if (!Directory.Exists(full))
                    continue;
                if (Directory.EnumerateFiles(full, pattern).Order(StringComparer.Ordinal).FirstOrDefault() is not { } match)
                    continue;
                var relative = Path.GetRelativePath(root, match).Replace('\\', '/');
                // It goes into a shell command.
                if (relative.IndexOfAny(['"', '%', '$', '`', '\n', '\r', '!']) < 0 && !found.Contains(relative, StringComparer.OrdinalIgnoreCase))
                    found.Add(relative);
                break;
            }
        }
        return found;
    }

    private static string? RootSolution(string root)
    {
        var solutions = Directory.EnumerateFiles(root, "*.sln").Concat(Directory.EnumerateFiles(root, "*.slnx")).ToList();
        return solutions.Count == 1 && Path.GetFileName(solutions[0]).IndexOfAny(['"', '%', '$', '`', '!']) < 0 ? Path.GetFileName(solutions[0]) : null;
    }

    [GeneratedRegex(@"\berror\s+(?!NU|MSB)[A-Z]{1,6}\d+\s*:")]
    private static partial Regex CompileError();

    [GeneratedRegex(@"\[InlineData\(([^)]*)\)\]")]
    private static partial Regex InlineData();

    [GeneratedRegex("\"([^\"]*)\"")]
    private static partial Regex QuotedText();

    [GeneratedRegex("//.*$")]
    private static partial Regex Comment();
}
