using Capataz.Core.Artifacts;
using Capataz.Core.Contracts;

namespace Capataz.Core.Kinds;

/// <summary>The built-in <c>motion</c> kind. Its checks depend on the engine: see <see cref="KindStageSource"/>.</summary>
internal static class MotionKind
{
    public static KindDefinition Definition { get; } = new(JobKinds.Motion, null, null,
        ["DESIGN.md", "timeline.json", "**/*.motion.json", "narration/**"],
        [
            new("out/**/*.mp4", ArtifactRoles.Final),
            new("out/**/*.webm", ArtifactRoles.Final),
            new("out/.capataz/frames/**", ArtifactRoles.Preview),
        ],
        [], null);
}
