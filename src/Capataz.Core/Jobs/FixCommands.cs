using Capataz.Core.Config;

namespace Capataz.Core.Jobs;

/// <summary>The command that may fix a failed build or test without a model: the repository's own, else a known one.</summary>
public static class FixCommands
{
    /// <summary>The name the fix command's repair attempts are recorded with.</summary>
    public const string WorkerName = "fix";

    private const int MaxAutoFiles = 60;

    public static readonly IReadOnlyDictionary<string, string?> Environment = new Dictionary<string, string?>
    {
        ["MSBUILDDISABLENODEREUSE"] = "1",
        ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
    };

    /// <summary>
    /// <c>fixCommand</c> of <c>.capataz.json</c>; without one and with <see cref="RepairOptions.AutoDetectFix"/>,
    /// <c>dotnet format</c> over the changed C# files when the repository's root holds exactly one solution, or else
    /// exactly one project. Null when there is nothing to run.
    /// </summary>
    public static string? Resolve(string repoPath, RepoConfig? config, RepairOptions options, IReadOnlyList<string> changedFiles)
    {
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
        return target is null
            ? null
            : $"dotnet format \"{Path.GetFileName(target)}\" --include {string.Join(' ', files.Select(f => $"\"{f}\""))}";
    }
}
