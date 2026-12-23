using Capataz.Core.Events;
using Capataz.Core.Media;

namespace Capataz.Core.Jobs;

/// <summary>A still of the delivery and the sample of the frame plan it shows.</summary>
public sealed record VisualFrame(string Path, FrameSample Sample);

/// <summary><paramref name="Contract"/> is the DESIGN.md of the delivery, when it has one.</summary>
/// <param name="References">Images the user attached, shown after the sheet.</param>
/// <param name="Unseen">What the writers were given, or could read, that the critic is not shown; null when the kind does not judge where facts come from.</param>
public sealed record VisualRequest(string Prompt, string? Contract, string Rubric, string SheetPath, IReadOnlyList<FrameSample> Frames,
    IReadOnlyList<string>? References = null, IReadOnlyList<string>? Unseen = null);

/// <summary>Reviews what a delivery looks like, on a provider that accepts images.</summary>
public interface IVisualCritic
{
    /// <summary>Null when no available provider accepts images.</summary>
    (string Provider, string? Model)? Choose();

    Task<CriticVerdict> ReviewAsync(VisualRequest request, CancellationToken ct);
}
