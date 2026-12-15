using System.Text.RegularExpressions;

namespace Capataz.Core.Git;

/// <summary>
/// The merge commands pass <c>--end-of-options</c>, which git only knows from 2.24. An older git answers with its usage
/// text, and every job then dies at the merge as "internal error". This names the real cause up front.
/// </summary>
public static partial class GitVersionCheck
{
    public static readonly Version Minimum = new(2, 24);

    /// <summary>The version in the output of <c>git --version</c> ("git version 2.56.1.windows.2"); null when unreadable.</summary>
    public static Version? Parse(string? output)
    {
        var match = VersionPattern().Match(output ?? "");
        if (!match.Success)
            return null;
        return new Version(int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
    }

    /// <summary>A message when this git is too old to run the jobs; null when it is fine or its version cannot be read.</summary>
    public static string? Problem(string? versionOutput) =>
        Parse(versionOutput) is { } v && v < Minimum
            ? $"git {v} is too old: Capataz needs git {Minimum} or newer (merges use --end-of-options). Update git, or every job will fail at the merge."
            : null;

    /// <summary>Asks the installed git for its version and returns <see cref="Problem"/>; null when git cannot run at all (that is reported elsewhere).</summary>
    public static async Task<string?> CheckAsync(GitClient git, CancellationToken ct = default)
    {
        try
        {
            var result = await git.RunAsync(Environment.CurrentDirectory, ["--version"], ct).ConfigureAwait(false);
            return result.Success ? Problem(result.StdOut) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"(\d+)\.(\d+)")]
    private static partial Regex VersionPattern();
}
