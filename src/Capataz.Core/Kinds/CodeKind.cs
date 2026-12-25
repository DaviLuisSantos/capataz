using Capataz.Core.Contracts;

namespace Capataz.Core.Kinds;

/// <summary>
/// The built-in <c>code</c> kind: no rules, outputs or checks of its own. The optional browser stage depends on the settings and
/// the repository: see <see cref="KindStageSource"/>.
/// </summary>
internal static class CodeKind
{
    public static KindDefinition Definition { get; } = new(JobKinds.Code, null, null, [], [], [], null);
}
