using System.Globalization;
using Capataz.Core.Media;

namespace Capataz.Core.Kinds.Engines;

/// <summary>The stages of a HyperFrames project.</summary>
public sealed class HyperFramesEngine(int? renderTimeoutSeconds = null, IReadOnlyList<string>? promoteWarnings = null)
    : IMotionEngine
{
    public const string EngineName = "hyperframes";

    public string Name => EngineName;

    public IReadOnlyList<NarrationCommand> NarrationCommands(string voice, string language) =>
        HyperFramesNarration.Commands(["hyperframes"], voice, language);

    public IReadOnlyList<CheckStage> Stages(MotionProject project, IReadOnlyList<FrameSample> samples, double scale)
    {
        var times = string.Join(",", samples.Select(s => s.Seconds.ToString("0.###", CultureInfo.InvariantCulture)));

        return
        [
            new("lint", "npx hyperframes lint --json", "subtask"),
            new("geometry", "npx hyperframes check --json --at-transitions", "integration", CheckStage.HyperFramesParse,
                PromoteWarnings: promoteWarnings),
            new("stills", $"npx hyperframes snapshot --at {times} --out out/.capataz/frames", "integration",
                Collect: ["out/.capataz/frames/**"], Frames: new StageFrames(samples, project.Width, project.Height)),
            new("render", "npx hyperframes render --format mp4 --output out/video.mp4", "final",
                Collect: ["out/**/*.mp4", "out/**/*.webm"], TimeoutSeconds: renderTimeoutSeconds),
        ];
    }
}
