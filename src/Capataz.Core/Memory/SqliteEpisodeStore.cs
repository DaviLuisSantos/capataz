using System.Text.Json;
using Capataz.Core.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Capataz.Core.Memory;

/// <summary>Job episodes in the job_episodes table (SQLite), indexed for full-text search under the source "episode".</summary>
public sealed class SqliteEpisodeStore(IDbContextFactory<CapatazDbContext> factory) : IEpisodeStore, IAsyncDisposable
{
    private const string Source = "episode";

    // SQLite has a single writer; one lock keeps the existence check and the insert together.
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    /// <summary>Stores the episode, replacing the one of the same job, and its index in one transaction.</summary>
    public async Task UpsertAsync(JobEpisode episode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(episode);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            var record = new JobEpisodeRecord
            {
                JobId = episode.JobId,
                RepoKey = episode.RepoKey,
                WorkspaceId = episode.WorkspaceId,
                Request = episode.Request,
                FilesJson = JsonSerializer.Serialize(episode.Files),
                Outcome = episode.Outcome,
                TestPassed = episode.TestPassed,
                RepairsJson = JsonSerializer.Serialize(episode.Repairs),
                Detail = episode.Detail,
                Commit = episode.Commit,
                FinishedAt = episode.FinishedAt,
            };
            var exists = await db.JobEpisodes.AnyAsync(x => x.JobId == episode.JobId, ct).ConfigureAwait(false);
            if (exists)
                db.JobEpisodes.Update(record);
            else
                db.JobEpisodes.Add(record);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            var body = SearchText.Expand(string.Join('\n', [episode.Request, .. episode.Files, .. episode.Repairs]));
            await SearchIndexWriter.ReplaceAsync(db, Source, episode.JobId, body, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<JobEpisode?> GetAsync(string jobId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var r = await db.JobEpisodes.AsNoTracking().FirstOrDefaultAsync(x => x.JobId == jobId, ct).ConfigureAwait(false);
        return r is null
            ? null
            : new JobEpisode(r.JobId, r.RepoKey, r.WorkspaceId, r.Request, List(r.FilesJson), r.Outcome, r.TestPassed,
                List(r.RepairsJson), r.Detail, r.Commit, r.FinishedAt);
    }

    public async Task<IReadOnlySet<string>> KnownJobIdsAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var ids = await db.JobEpisodes.AsNoTracking().Select(x => x.JobId).ToListAsync(ct).ConfigureAwait(false);
        return ids.ToHashSet(StringComparer.Ordinal);
    }

    private static IReadOnlyList<string> List(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public ValueTask DisposeAsync()
    {
        _writeLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
