using Capataz.Core.Artifacts;
using Capataz.Core.Config;
using Capataz.Core.Contracts;

namespace Capataz.Core.Kinds;

/// <summary>Resolves what each job kind asks for, applying the repository's <c>.capataz.json</c>.</summary>
public sealed class KindRegistry : IKindRegistry
{
    public KindDefinition Resolve(string kind, RepoConfig? repo)
    {
        var name = JobKinds.Normalize(kind);
        var definition = name switch
        {
            JobKinds.Code => CodeKind.Definition,
            JobKinds.Motion => MotionKind.Definition,
            JobKinds.Document => DocumentKind.Definition,
            JobKinds.General => GeneralKind.Definition,
            _ => new KindDefinition(name, null, null, [], [], [], null),
        };

        if (repo?.Outputs is not { Count: > 0 } outputs) return definition;

        var own = definition with { Outputs = [.. outputs.Select(ToSpec)] };
        return name == JobKinds.General ? own with { WorkerRules = GeneralKind.WorkerRulesFor(own.Outputs) } : own;
    }

    private static OutputSpec ToSpec(RepoOutput output)
    {
        var glob = output.Glob;
        if (string.IsNullOrWhiteSpace(glob) || LeavesRoot(glob))
            throw new InvalidDataException($"{RepoConfig.FileName}: output glob '{glob}' must stay inside the repository");

        return new OutputSpec(glob, string.IsNullOrWhiteSpace(output.Role) ? ArtifactRoles.Final : output.Role);
    }

    private static bool LeavesRoot(string glob) =>
        glob.Contains(':') || glob[0] is '/' or '\\' || glob.Split('/', '\\').Contains("..");
}
