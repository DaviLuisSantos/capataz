using Capataz.Core.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Capataz.Core.Workspaces;

/// <summary>Thread metadata store backed by SQLite.</summary>
public sealed class SqliteThreadMetadataStore(
    IDbContextFactory<CapatazDbContext> factory,
    TimeProvider time) : IThreadMetadataStore, IAsyncDisposable
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>
    /// Writes one at a time: two writers that both find no record (the title service and a PATCH) would both insert,
    /// and the second would fail on the key and lose its change.
    /// </summary>
    private readonly SemaphoreSlim _writes = new(1, 1);

    public async Task<IReadOnlyList<ThreadMetadata>> ListAsync(string? workspaceId = null, bool includeArchived = false, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var query = db.ThreadMetadata.AsNoTracking();
        if (workspaceId is not null)
            query = query.Where(t => t.WorkspaceId == workspaceId);
        else
            query = query.Where(t => t.WorkspaceId == null);
        if (!includeArchived)
            query = query.Where(t => !t.Archived);
        var records = await query.ToListAsync(ct).ConfigureAwait(false);
        return records
            .OrderByDescending(r => r.Pinned)
            .ThenByDescending(r => r.UpdatedAt)
            .Select(r => new ThreadMetadata(
                r.RootJobId,
                r.WorkspaceId,
                r.Title,
                r.Pinned,
                r.Archived,
                r.MovedFromWorkspaceId,
                r.SummaryCheckpoint,
                r.CreatedAt,
                r.UpdatedAt)).ToList();
    }

    public async Task<ThreadMetadata?> GetAsync(string rootJobId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var r = await db.ThreadMetadata.AsNoTracking()
            .FirstOrDefaultAsync(t => t.RootJobId == rootJobId, ct).ConfigureAwait(false);
        if (r is null)
            return null;
        return new ThreadMetadata(
            r.RootJobId,
            r.WorkspaceId,
            r.Title,
            r.Pinned,
            r.Archived,
            r.MovedFromWorkspaceId,
            r.SummaryCheckpoint,
            r.CreatedAt,
            r.UpdatedAt);
    }

    public async Task<ThreadMetadata> EnsureAsync(string rootJobId, string? workspaceId = null, string? summaryCheckpoint = null, CancellationToken ct = default)
    {
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await EnsureCoreAsync(rootJobId, workspaceId, summaryCheckpoint, ct).ConfigureAwait(false);
        }
        finally
        {
            _writes.Release();
        }
    }

    private async Task<ThreadMetadata> EnsureCoreAsync(string rootJobId, string? workspaceId, string? summaryCheckpoint, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var existing = await db.ThreadMetadata.FirstOrDefaultAsync(t => t.RootJobId == rootJobId, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            var updated = false;
            if (workspaceId is not null && existing.WorkspaceId == null)
            {
                existing.WorkspaceId = workspaceId;
                updated = true;
            }
            if (summaryCheckpoint is not null && existing.SummaryCheckpoint == null)
            {
                existing.SummaryCheckpoint = summaryCheckpoint;
                updated = true;
            }
            if (updated)
            {
                existing.UpdatedAt = _time.GetUtcNow();
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            return new ThreadMetadata(
                existing.RootJobId,
                existing.WorkspaceId,
                existing.Title,
                existing.Pinned,
                existing.Archived,
                existing.MovedFromWorkspaceId,
                existing.SummaryCheckpoint,
                existing.CreatedAt,
                existing.UpdatedAt);
        }

        var now = _time.GetUtcNow();
        var record = new ThreadMetadataRecord
        {
            RootJobId = rootJobId,
            WorkspaceId = workspaceId,
            Title = null,
            Pinned = false,
            Archived = false,
            MovedFromWorkspaceId = null,
            SummaryCheckpoint = summaryCheckpoint,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.ThreadMetadata.Add(record);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new ThreadMetadata(
            record.RootJobId,
            record.WorkspaceId,
            record.Title,
            record.Pinned,
            record.Archived,
            record.MovedFromWorkspaceId,
            record.SummaryCheckpoint,
            record.CreatedAt,
            record.UpdatedAt);
    }

    public async Task<ThreadMetadata> PatchAsync(string rootJobId, ThreadMetadataPatch patch, CancellationToken ct = default)
    {
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await PatchCoreAsync(rootJobId, patch, ct).ConfigureAwait(false);
        }
        finally
        {
            _writes.Release();
        }
    }

    private async Task<ThreadMetadata> PatchCoreAsync(string rootJobId, ThreadMetadataPatch patch, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var existing = await db.ThreadMetadata.FirstOrDefaultAsync(t => t.RootJobId == rootJobId, ct).ConfigureAwait(false);
        var now = _time.GetUtcNow();

        if (existing is null)
        {
            // Create new record
            var record = new ThreadMetadataRecord
            {
                RootJobId = rootJobId,
                WorkspaceId = patch.WorkspaceId,
                Title = patch.Title?.Trim(),
                Pinned = patch.Pinned ?? false,
                Archived = patch.Archived ?? false,
                MovedFromWorkspaceId = null,
                SummaryCheckpoint = patch.SummaryCheckpoint,
                CreatedAt = now,
                UpdatedAt = now
            };

            // Validate workspace exists if WorkspaceId is provided
            if (patch.WorkspaceId is not null)
            {
                var wsExists = await db.Workspaces.AnyAsync(w => w.Id == patch.WorkspaceId, ct).ConfigureAwait(false);
                if (!wsExists)
                    throw new KeyNotFoundException($"Workspace '{patch.WorkspaceId}' not found.");
            }

            if (patch.ClearWorkspace)
                record.WorkspaceId = null;

            if (patch.ClearTitle)
                record.Title = null;

            db.ThreadMetadata.Add(record);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new ThreadMetadata(
                record.RootJobId,
                record.WorkspaceId,
                record.Title,
                record.Pinned,
                record.Archived,
                record.MovedFromWorkspaceId,
                record.SummaryCheckpoint,
                record.CreatedAt,
                record.UpdatedAt);
        }

        // Update existing record
        var previousWorkspaceId = existing.WorkspaceId;

        if (patch.ClearWorkspace)
        {
            existing.WorkspaceId = null;
            if (previousWorkspaceId is not null)
                existing.MovedFromWorkspaceId = previousWorkspaceId;
        }
        else if (patch.WorkspaceId is not null)
        {
            if (patch.WorkspaceId != existing.WorkspaceId)
            {
                var wsExists = await db.Workspaces.AnyAsync(w => w.Id == patch.WorkspaceId, ct).ConfigureAwait(false);
                if (!wsExists)
                    throw new KeyNotFoundException($"Workspace '{patch.WorkspaceId}' not found.");

                if (existing.WorkspaceId is not null)
                    existing.MovedFromWorkspaceId = existing.WorkspaceId;
                existing.WorkspaceId = patch.WorkspaceId;
            }
        }

        if (patch.ClearTitle)
            existing.Title = null;
        else if (patch.Title is not null)
            existing.Title = patch.Title.Trim();

        if (patch.Pinned.HasValue)
            existing.Pinned = patch.Pinned.Value;

        if (patch.Archived.HasValue)
            existing.Archived = patch.Archived.Value;

        if (patch.SummaryCheckpoint is not null)
            existing.SummaryCheckpoint = patch.SummaryCheckpoint;

        existing.UpdatedAt = now;

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new ThreadMetadata(
            existing.RootJobId,
            existing.WorkspaceId,
            existing.Title,
            existing.Pinned,
            existing.Archived,
            existing.MovedFromWorkspaceId,
            existing.SummaryCheckpoint,
            existing.CreatedAt,
            existing.UpdatedAt);
    }

    public async Task<bool> DeleteAsync(string rootJobId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var existing = await db.ThreadMetadata.FirstOrDefaultAsync(t => t.RootJobId == rootJobId, ct).ConfigureAwait(false);
        if (existing is null)
            return false;

        db.ThreadMetadata.Remove(existing);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        // No unmanaged resources to dispose
    }
}
