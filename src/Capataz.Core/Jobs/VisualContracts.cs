using Capataz.Core.Events;
using Capataz.Core.Media;

namespace Capataz.Core.Jobs;

/// <summary>A still of the delivery and the sample of the frame plan it shows.</summary>
public sealed record VisualFrame(string Path, FrameSample Sample);

/// <summary><paramref name="Contract"/> is the DESIGN.md of the delivery, when it has one.</summary>
/// <param name="References">Images the user attached, shown after the sheet.</param>
public sealed record VisualRequest(string Prompt, string? Contract, string Rubric, string SheetPath, IReadOnlyList<FrameSample> Frames,
    IReadOnlyList<string>? References = null);

/// <summary>A null <paramref name="Review"/> means there was no review, and <paramref name="Skipped"/> says why.</summary>
public sealed record VisualVerdict(CriticReview? Review, string? Provider, string? Model, string? Skipped);

/// <summary>Reviews what a delivery looks like, on a provider that accepts images.</summary>
public interface IVisualCritic
{
    /// <summary>Null when no available provider accepts images.</summary>
    (string Provider, string? Model)? Choose();

    Task<VisualVerdict> ReviewAsync(VisualRequest request, CancellationToken ct);
}
