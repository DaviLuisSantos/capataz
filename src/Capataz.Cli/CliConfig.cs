using Capataz.Core.Config;
using Capataz.Core.Contracts;
using Capataz.Core.Projects;

namespace Capataz.Cli;

/// <summary>
/// The effective settings of a <c>run</c>. Commands: command line first, then <c>.capataz.json</c>; when neither gives a
/// test or build command, <see cref="ProjectDetector"/> on the working directory (<see cref="DetectedKind"/> is set).
/// </summary>
public sealed record RunSettings(
    string? TestCommand,
    string? BuildCommand,
    IReadOnlyList<string>? Workers,
    bool PlanOnly,
    string? BaseRef,
    string? SingleWorker,
    bool IncludeUncommitted,
    bool ForceClaude,
    bool SkipPlan = false,
    string? DetectedKind = null,
    bool ForcePlan = false,
    bool ExplicitWorkers = false,
    string? Model = null,
    string? Effort = null,
    bool AdoptFolder = false,
    string? Kind = null,
    string? Profile = null)
{
    /// <summary>Whether a job with these settings ends without verification for lack of a test command.</summary>
    public bool LacksTests => TestCommand is null && JobKinds.VerifiedByTests(Kind);

    public static RunSettings Resolve(CliArgs args, RepoConfig? repo, string? workingDirectory = null)
    {
        var test = Pick(args.Get("test"), repo?.TestCommand);
        var build = Pick(args.Get("build"), repo?.BuildCommand);
        string? kind = null;
        if (test is null && build is null && workingDirectory is not null && ProjectDetector.Detect(workingDirectory) is { } detected)
        {
            test = detected.TestCommand;
            build = detected.BuildCommand;
            kind = detected.Kind;
        }

        return new RunSettings(
            test,
            build,
            CliArgs.SplitList(args.Get("workers")) is { } cli ? cli
                : repo?.Workers is { Count: > 0 } fromRepo ? fromRepo : null,
            args.Has("plan-only"),
            Pick(args.Get("base"), null),
            Pick(args.Get("worker"), null),
            args.Has("include-uncommitted"),
            args.Has("force-claude"),
            args.Has("skip-plan"),
            kind,
            args.Has("plan") || !string.IsNullOrWhiteSpace(args.Get("profile")),
            CliArgs.SplitList(args.Get("workers")) is not null,
            Pick(args.Get("model"), null),
            Pick(args.Get("effort"), null),
            args.Has("adopt-folder"),
            Pick(args.Get("kind"), repo?.Kind),
            Pick(args.Get("profile"), null)?.Trim());
    }

    private static string? Pick(string? cli, string? repo) =>
        !string.IsNullOrWhiteSpace(cli) ? cli : !string.IsNullOrWhiteSpace(repo) ? repo : null;
}
