namespace Capataz.Core.Jobs;

/// <summary>A text the critic reads, with the name a finding gives it.</summary>
public sealed record ReviewedText(string Name, string Content);

/// <param name="Prompt">The request, with its issues, the earlier conversation and what was sent to the workers while they ran.</param>
/// <param name="Contract">The contract of the delivery (.capataz-work/BRIEF.md), or the BRIEF.md of the root, when there is one.</param>
/// <param name="Files">The text files being delivered.</param>
/// <param name="Sources">What the writer was given besides the request.</param>
/// <param name="Unseen">What the writer was given, or delivers, that the critic cannot be shown.</param>
/// <param name="OldContract">The contract was there before this job, so it may be about something else.</param>
public sealed record TextRequest(string Prompt, ReviewedText? Contract, string Rubric, IReadOnlyList<ReviewedText> Files,
    IReadOnlyList<ReviewedText> Sources, IReadOnlyList<string> Unseen, bool OldContract = false);

/// <summary>Reads what a delivery says, against the request.</summary>
public interface ITextCritic
{
    /// <summary>Null when the critic is off or no provider is available.</summary>
    (string Provider, string? Model)? Choose();

    Task<CriticVerdict> ReviewAsync(TextRequest request, CancellationToken ct);
}
