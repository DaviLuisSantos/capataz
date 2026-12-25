using System.Text.RegularExpressions;
using Capataz.Core.Processes;
using Capataz.Core.Config;

namespace Capataz.Core.Jobs;

/// <summary>The command that may fix a failed build or test without a model: the repository's own, else a known one.</summary>
public static partial class FixCommands
{
    /// <summary>The name the fix command's repair attempts are recorded with.</summary>
    public const string WorkerName = "fix";

    private const int MaxAutoFiles = 60;

    public static readonly IReadOnlyDictionary<string, string?> Environment = ToolEnvironment.Clean;

    [GeneratedRegex(@"\berror\s+((IDE|SA|CA)\d{4}|WHITESPACE)\b|\bdotnet\s+format\b", RegexOptions.IgnoreCase)]
    private static partial Regex FormatDiagnostic();

    // Compile, project and restore errors, and failed tests (VSTest and xUnit): nothing a formatter fixes.
    [GeneratedRegex(@"\berror\s+(CS|MSB|NU)\d+|^\s*Failed\s+[\w+`]+\.[\w+`]+|\[FAIL\]", RegexOptions.IgnoreCase)]
    private static partial Regex BeyondFormat();

    /// <summary>
    /// Whether the failure is one <c>dotnet format</c> can fix: a style or analyzer diagnostic reported as an error,
    /// with no compile, project, restore or test failure next to it.
    /// </summary>
    public static bool LogAsksForFormat(IReadOnlyList<string> failureTail) =>
        failureTail.Any(FormatDiagnostic().IsMatch) && !failureTail.Any(BeyondFormat().IsMatch);

    /// <summary>
    /// <c>fixCommand</c> of <c>.capataz.json</c>; without one and with <see cref="RepairOptions.AutoDetectFix"/>,
    /// <c>dotnet format</c> over the changed C# files when the repository's root holds exactly one solution, or else
    /// exactly one project. Null when there is nothing to run. <paramref name="autoDetected"/> tells that the command
    /// is that <c>dotnet format</c> and not the repository's own.
    /// </summary>
    public static string? Resolve(
        string repoPath, RepoConfig? config, RepairOptions options, IReadOnlyList<string> changedFiles, out bool autoDetected)
    {
        autoDetected = false;
        if (!string.IsNullOrWhiteSpace(config?.FixCommand))
            return config.FixCommand.Trim();
        if (!options.AutoDetectFix || !Directory.Exists(repoPath))
            return null;

        var files = changedFiles
            .Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !f.Contains('"') && !Path.IsPathRooted(f))
            .Select(f => f.Replace('\\', '/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (files.Count is 0 or > MaxAutoFiles)
            return null;

        var solutions = Directory.EnumerateFiles(repoPath, "*.sln").Concat(Directory.EnumerateFiles(repoPath, "*.slnx")).ToList();
        var target = solutions.Count == 1
            ? solutions[0]
            : solutions.Count == 0 && Directory.EnumerateFiles(repoPath, "*.csproj").ToList() is [var project] ? project : null;
        if (target is null)
            return null;
        autoDetected = true;
        return $"dotnet format \"{Path.GetFileName(target)}\" --include {string.Join(' ', files.Select(f => $"\"{f}\""))}";
    }
}
