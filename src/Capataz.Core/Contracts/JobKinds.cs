namespace Capataz.Core.Contracts;

/// <summary>What a job delivers. A missing kind means <see cref="Code"/>.</summary>
public static class JobKinds
{
    public const string Code = "code", Motion = "motion", Document = "document";

    public static bool IsKnown(string? kind) => Normalize(kind) is Code or Motion or Document;

    public static string Normalize(string? kind) =>
        string.IsNullOrWhiteSpace(kind) ? Code : kind.ToLowerInvariant();
}
