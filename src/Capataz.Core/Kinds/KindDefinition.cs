using Capataz.Core.Config;
using Capataz.Core.Media;

namespace Capataz.Core.Kinds;

public sealed record OutputSpec(string Glob, string Role);

/// <param name="Command">
/// Run by the shell; empty in a stage Capataz runs itself (<see cref="FactsParse"/>, <see cref="OutputsParse"/>,
/// <see cref="BrowserParse"/>).
/// </param>
public sealed record CheckStage(string Id, string Command, string When, string Parse = "exit",
    IReadOnlyList<string>? Collect = null, int? TimeoutSeconds = null, bool Blocking = true, StageFrames? Frames = null,
    IReadOnlyList<string>? PromoteWarnings = null)
{
    /// <summary>The <c>Parse</c> of a stage with no command: <see cref="FactualAudit"/> on what the job wrote.</summary>
    public const string FactsParse = "facts";

    /// <summary>The <c>Parse</c> of a stage that runs <c>typst compile</c>: <see cref="Engines.TypstDiagnostics"/>.</summary>
    public const string TypstParse = "typst";

    /// <summary>The <c>Parse</c> of a stage that runs <c>hyperframes check --json</c>: its findings, and what the source of the film adds.</summary>
    public const string HyperFramesParse = "hyperframes";

    /// <summary>Whether the command prints a report of findings in JSON.</summary>
    public bool ReportsJson => Parse is "findings-json" or HyperFramesParse;

    /// <summary>The <c>Parse</c> of a stage with no command: <see cref="GeneralValidator"/> on the outputs the job wrote.</summary>
    public const string OutputsParse = "outputs";

    /// <summary>The structure of the outputs, for the kinds whose workers write them.</summary>
    public static CheckStage Outputs { get; } = new("outputs", "", "integration", OutputsParse);

    /// <summary>The factual audit of a delivery, for the kinds that deliver text.</summary>
    public static CheckStage Facts { get; } = new("facts", "", "integration", FactsParse);

    /// <summary>The <c>Parse</c> of a stage with no command: the preview of the delivery, opened in a browser.</summary>
    public const string BrowserParse = "browser";

    /// <summary>The browser check of a code delivery; what it finds stops the job only with <c>BrowserChecks:FailOn*</c>.</summary>
    public static CheckStage Browser { get; } = new("browser", "", "integration", BrowserParse, Blocking: false);
}

/// <param name="WorkingFiles">Globs of what the workers write on the way to the outputs, besides the contract.</param>
public sealed record KindDefinition(string Name, string? LeadRules, string? WorkerRules,
    IReadOnlyList<string> ContractFiles, IReadOnlyList<OutputSpec> Outputs, IReadOnlyList<CheckStage> Checks,
    string? VisualRubric, bool RequiresContract = false, bool ContractWhenSplit = false, string? TextRubric = null,
    IReadOnlyList<string>? WorkingFiles = null)
{
    /// <summary>The contract files of a plan with that many subtasks; null when it needs no contract.</summary>
    public IReadOnlyList<string>? ContractOf(int subtasks) =>
        RequiresContract || (ContractWhenSplit && subtasks > 1) ? ContractFiles : null;

    /// <summary>
    /// The paths that are a delivery, in their order: the outputs (all, or those of <paramref name="role"/>), without the
    /// contract and the working files. One of these counts only for a glob that starts by its file or folder.
    /// </summary>
    /// <param name="paths">All that the job added or changed.</param>
    public IReadOnlyList<string> Delivered(IEnumerable<string> paths, string? role = null)
    {
        IReadOnlyList<OutputSpec> outputs = role is null ? Outputs : [.. Outputs.Where(o => o.Role == role)];
        var named = outputs.Select(o => Start(o.Glob)).Where(s => s.IndexOfAny(['*', '?']) < 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return OutputFiles.Of(paths, outputs,
            [.. ContractFiles.Concat(WorkingFiles ?? []).Where(g => !named.Contains(Start(g)))]);

        static string Start(string glob) => glob.Replace('\\', '/').Split('/').FirstOrDefault(part => part != ".") ?? "";
    }
}

public interface IKindRegistry
{
    KindDefinition Resolve(string kind, RepoConfig? repo);
}
