using System.Globalization;
using Capataz.Core.Media;

namespace Capataz.Core.Kinds.Engines;

/// <summary>The stages of a Remotion project. Props, when a command needs them, go in a file, never inline.</summary>
public sealed class RemotionEngine(int? renderTimeoutSeconds = null, IReadOnlyList<string>? promoteWarnings = null)
    : IMotionEngine
{
    public const string EngineName = "remotion";

    /// <summary>A Remotion project does not depend on HyperFrames: its narration runs this version.</summary>
    public const string NarrationCliVersion = "0.10.63";

    /// <summary>Relative worktree path where <c>CheckPipeline</c> materializes the Remotion geometry inspector.</summary>
    public const string GeometryScriptPath = ".capataz/remotion-geometry.mjs";

    /// <summary>Relative worktree path where <c>CheckPipeline</c> writes the planned frames JSON.</summary>
    public const string GeometryFramesPath = ".capataz/frames.json";

    /// <summary>Manifest resource name of the embedded <c>remotion-geometry.mjs</c> script.</summary>
    public const string GeometryResourceName = "Capataz.Core.Kinds.Engines.remotion-geometry.mjs";

    public string Name => EngineName;

    public IReadOnlyList<NarrationCommand> NarrationCommands(string voice, string language) =>
        HyperFramesNarration.Commands(["--yes", $"hyperframes@{NarrationCliVersion}"], voice, language);

    public IReadOnlyList<CheckStage> Stages(MotionProject project, IReadOnlyList<FrameSample> samples, double scale)
    {
        var frames = string.Join(",", samples.Select(s => s.Frame.ToString(CultureInfo.InvariantCulture)));
        var size = scale.ToString("0.###", CultureInfo.InvariantCulture);
        var stageFrames = new StageFrames(samples, project.Width, project.Height);

        return
        [
            new("lint", "npx tsc --noEmit", "subtask"),
            // A subtask gets one repair for its lint and goes on: a type error left here renders an empty frame, not a failure.
            new("types", "npx tsc --noEmit --noUnusedLocals false", "integration"),
            new("geometry",
                $"node {GeometryScriptPath} {project.Composition} {GeometryFramesPath}",
                "integration", Parse: "findings-json",
                Frames: stageFrames,
                PromoteWarnings: promoteWarnings),
            new("stills",
                $"npx remotion render {project.Composition} out/.capataz/frames --sequence --frames={frames} --scale={size} --image-format=jpeg",
                "integration", Collect: ["out/.capataz/frames/**"],
                Frames: stageFrames),
            new("render", $"npx remotion render {project.Composition} out/video.mp4", "final",
                Collect: ["out/**/*.mp4", "out/**/*.webm"], TimeoutSeconds: renderTimeoutSeconds),
        ];
    }
}
