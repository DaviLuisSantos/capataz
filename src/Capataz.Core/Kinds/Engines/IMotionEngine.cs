using Capataz.Core.Media;

namespace Capataz.Core.Kinds.Engines;

/// <summary>What an engine renders: the composition id and the entry file of the project.</summary>
public sealed record MotionProject(string Composition, string Entry);

/// <summary>Builds the verification stages of a motion project for one engine.</summary>
public interface IMotionEngine
{
    string Name { get; }

    /// <param name="samples">The frames to render as stills.</param>
    /// <param name="scale">Size of the stills relative to the video.</param>
    IReadOnlyList<CheckStage> Stages(MotionProject project, IReadOnlyList<FrameSample> samples, double scale);
}
