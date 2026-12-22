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
        [], Rubric);

    private const string Rubric = """
        1. hierarchy: in each frame it is clear what to read first, second and third.
        2. palette_typography: colors and typefaces are the ones of the design contract.
        3. composition: the frame is balanced and has room to breathe; nothing is crammed or left adrift.
        4. legibility: text and key shapes read against the background actually behind them.
        5. continuity: neighboring scenes look like parts of the same piece.
        6. content: what the scene shows is what was asked for.
        Overflow, overlap, numeric contrast, minimum size and timing are measured by automated checks: do not judge them.
        """;
}
