using Capataz.Core.Config;
using Capataz.Core.Media;

namespace Capataz.Core.Kinds;

public sealed record OutputSpec(string Glob, string Role);

public sealed record CheckStage(string Id, string Command, string When, string Parse = "exit",
    IReadOnlyList<string>? Collect = null, int? TimeoutSeconds = null, bool Blocking = true, StageFrames? Frames = null);

public sealed record KindDefinition(string Name, string? LeadRules, string? WorkerRules,
    IReadOnlyList<string> ContractFiles, IReadOnlyList<OutputSpec> Outputs, IReadOnlyList<CheckStage> Checks,
    string? VisualRubric, bool RequiresContract = false);

public interface IKindRegistry
{
    KindDefinition Resolve(string kind, RepoConfig? repo);
}
