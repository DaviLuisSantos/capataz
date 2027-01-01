namespace Capataz.Core.Workspaces;

/// <summary>Persisted workspace (project) store.</summary>
public interface IWorkspaceStore
{
    /// <summary>Lists workspaces ordered by UpdatedAt descending.</summary>
    Task<IReadOnlyList<WorkspaceSummary>> ListAsync(bool includeArchived = false, CancellationToken ct = default);

    /// <summary>Returns full workspace detail with context items, or null if not found.</summary>
    Task<WorkspaceDetail?> GetAsync(string id, CancellationToken ct = default);

    /// <summary>Creates a new workspace and returns its detail.</summary>
    Task<WorkspaceDetail> CreateAsync(WorkspaceUpsert input, CancellationToken ct = default);

    /// <summary>Updates an existing workspace. Returns null if not found.</summary>
    Task<WorkspaceDetail?> UpdateAsync(string id, WorkspaceUpsert input, CancellationToken ct = default);

    /// <summary>Pauses a workspace, or takes it back with null. Returns null if not found.</summary>
    Task<WorkspaceDetail?> SetPauseAsync(string id, WorkspacePause? pause, CancellationToken ct = default);

    /// <summary>Deletes a workspace. Returns true if deleted, false if not found.
    /// Context items cascade delete. Thread metadata gets WorkspaceId set to null (SET NULL).</summary>
    Task<bool> DeleteAsync(string id, CancellationToken ct = default);

    /// <summary>Adds a context item to a workspace. Returns null if workspace not found.</summary>
    Task<WorkspaceContextItem?> AddContextItemAsync(string workspaceId, WorkspaceContextItemCreate input, CancellationToken ct = default);

    /// <summary>Updates a context item's label, value (notes only), pin state, or sort order.
    /// Fields left null in the patch are unchanged. Returns the updated item, or null if not found.</summary>
    Task<WorkspaceContextItem?> UpdateContextItemAsync(string workspaceId, string itemId, WorkspaceContextItemPatch patch, CancellationToken ct = default);

    /// <summary>Removes a context item from a workspace. Returns true if removed, false if not found.</summary>
    Task<bool> RemoveContextItemAsync(string workspaceId, string itemId, CancellationToken ct = default);

    /// <summary>Increments the completed jobs counter for a workspace. Returns the updated workspace detail.</summary>
    Task<WorkspaceDetail?> IncrementCompletedJobsAsync(string workspaceId, CancellationToken ct = default);

    /// <summary>Saves a pending instructions proposal for review. Returns the updated workspace detail.</summary>
    Task<WorkspaceDetail?> SavePendingInstructionsAsync(string workspaceId, string instructions, string? reason, CancellationToken ct = default);

    /// <summary>Applies new instructions, preserving the previous value for revert capability. Returns the updated workspace detail.</summary>
    Task<WorkspaceDetail?> ApplyInstructionsAsync(string workspaceId, string instructions, string? reason, bool clearPending, CancellationToken ct = default);

    /// <summary>Accepts the pending instructions proposal, making it active. Returns the updated workspace detail.</summary>
    Task<WorkspaceDetail?> AcceptPendingInstructionsAsync(string workspaceId, CancellationToken ct = default);

    /// <summary>Discards the pending instructions proposal. Returns the updated workspace detail.</summary>
    Task<WorkspaceDetail?> DiscardPendingInstructionsAsync(string workspaceId, CancellationToken ct = default);

    /// <summary>Reverts instructions to the previous version. Returns the updated workspace detail.</summary>
    Task<WorkspaceDetail?> RevertInstructionsAsync(string workspaceId, CancellationToken ct = default);
}

/// <summary>Thread (session) metadata store for pinning, archiving, workspace moves, and split tracking.</summary>
public interface IThreadMetadataStore
{
    /// <summary>Lists thread metadata. When workspaceId is provided, filters to that workspace.</summary>
    Task<IReadOnlyList<ThreadMetadata>> ListAsync(string? workspaceId = null, bool includeArchived = false, CancellationToken ct = default);

    /// <summary>Returns thread metadata by root job id, or null if not found.</summary>
    Task<ThreadMetadata?> GetAsync(string rootJobId, CancellationToken ct = default);

    /// <summary>Ensures thread metadata exists. If already exists, preserves existing title/pinned/archived
    /// and fills WorkspaceId/SummaryCheckpoint only if still null (or when row is newly created).</summary>
    Task<ThreadMetadata> EnsureAsync(string rootJobId, string? workspaceId = null, string? summaryCheckpoint = null, CancellationToken ct = default);

    /// <summary>Updates thread metadata (upsert if missing). Validates destination workspace exists when WorkspaceId is set.</summary>
    Task<ThreadMetadata> PatchAsync(string rootJobId, ThreadMetadataPatch patch, CancellationToken ct = default);

    /// <summary>Deletes thread metadata row. Returns true if deleted, false if not found.</summary>
    Task<bool> DeleteAsync(string rootJobId, CancellationToken ct = default);
}
