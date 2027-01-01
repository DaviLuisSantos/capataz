using Capataz.Core.Events;
using Capataz.Core.Media;

namespace Capataz.Core.Jobs;

/// <summary>A still of the delivery and the sample of the frame plan it shows.</summary>
public sealed record VisualFrame(string Path, FrameSample Sample, (int Width, int Height)? Film = null);

/// <summary><paramref name="Contract"/> is the DESIGN.md of the delivery, when it has one.</summary>
/// <param name="References">Images the user attached, shown after the sheet.</param>
/// <param name="Unseen">What the writers were given, or could read, that the critic is not shown; null when the kind does not judge where facts come from.</param>
/// <param name="Outlined">Whether the sheet draws a line around each frame, as it does for a film.</param>
/// <param name="MoreSheets">The sheets that go on from the first one, when the frames do not fit in it.</param>
public sealed record VisualRequest(string Prompt, string? Contract, string Rubric, string SheetPath, IReadOnlyList<FrameSample> Frames,
    IReadOnlyList<string>? References = null, IReadOnlyList<string>? Unseen = null,
    bool Outlined = false, IReadOnlyList<string>? MoreSheets = null);

/// <summary>Reviews what a delivery looks like, on a provider that accepts images.</summary>
public interface IVisualCritic
{
    /// <summary>Null when no available provider accepts images.</summary>
    (string Provider, string? Model)? Choose();

    Task<CriticVerdict> ReviewAsync(VisualRequest request, CancellationToken ct);
}
