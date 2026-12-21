namespace Capataz.Core.Memory;

/// <summary>What happened in one finished job. Outcome is completed, failed, cancelled or discarded.</summary>
public sealed record JobEpisode(string JobId, string RepoKey, string? WorkspaceId, string Request, IReadOnlyList<string> Files,
    string Outcome, bool? TestPassed, IReadOnlyList<string> Repairs, string? Detail, string? Commit, DateTimeOffset FinishedAt);

public interface IEpisodeStore
{
    Task UpsertAsync(JobEpisode episode, CancellationToken ct);
    Task<JobEpisode?> GetAsync(string jobId, CancellationToken ct);
    Task<IReadOnlySet<string>> KnownJobIdsAsync(CancellationToken ct);
}
