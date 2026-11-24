namespace Capataz.Core.Jobs;

public sealed record IntegrationRequest(
    string JobId,
    string RepoPath,
    string BaseRef,
    string BaseCommit,
    IReadOnlyList<string> OrderedBranches);

public enum IntegrationStatus { Merged, Conflict, Cancelled }

public sealed record IntegrationOutcome(
    IntegrationStatus Status,
    string Branch,
    string? Commit,
    string? ConflictBranch,
    IReadOnlyList<string> ConflictFiles);
