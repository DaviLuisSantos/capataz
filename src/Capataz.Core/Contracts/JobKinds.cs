namespace Capataz.Core.Contracts;

/// <summary>What a job delivers. A missing kind means <see cref="Code"/>.</summary>
public static class JobKinds
{
    public const string Code = "code", Motion = "motion", Document = "document", General = "general";

    public static bool IsKnown(string? kind) => Normalize(kind) is Code or Motion or Document or General;

    /// <summary>
    /// Whether the workers write the outputs themselves. They are then part of the commit, even where git ignores them, and reach
    /// the user's folder with the merge; the outputs of the other kinds come from a command and are only kept as artifacts.
    /// </summary>
    public static bool CommitsOutputs(string? kind) => Normalize(kind) == General;

    /// <summary>
    /// Whether a test command is what verifies the delivery: only for code. The other kinds have their own checks and reviews.
    /// </summary>
    public static bool VerifiedByTests(string? kind) => Normalize(kind) == Code || !IsKnown(kind);

    public static string Normalize(string? kind) =>
        string.IsNullOrWhiteSpace(kind) ? Code : kind.ToLowerInvariant();
}
