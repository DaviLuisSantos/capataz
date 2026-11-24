using Capataz.Core.Config;

namespace Capataz.Cli;

/// <summary>The effective settings of a <c>run</c>: command line first, then <c>.capataz.json</c>, then nothing.</summary>
public sealed record RunSettings(
    string? TestCommand,
    string? BuildCommand,
    IReadOnlyList<string>? Workers,
    bool PlanOnly,
    string? BaseRef,
    string? SingleWorker,
    bool IncludeUncommitted,
    bool ForceClaude)
{
    public static RunSettings Resolve(CliArgs args, RepoConfig? repo) => new(
        Pick(args.Get("test"), repo?.TestCommand),
        Pick(args.Get("build"), repo?.BuildCommand),
        CliArgs.SplitList(args.Get("workers")) is { } cli ? cli
            : repo?.Workers is { Count: > 0 } fromRepo ? fromRepo : null,
        args.Has("plan-only"),
        Pick(args.Get("base"), null),
        Pick(args.Get("worker"), null),
        args.Has("include-uncommitted"),
        args.Has("force-claude"));

    private static string? Pick(string? cli, string? repo) =>
        !string.IsNullOrWhiteSpace(cli) ? cli : !string.IsNullOrWhiteSpace(repo) ? repo : null;
}
