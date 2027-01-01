using Capataz.Core.Persistence;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Capataz.Core.Workspaces;

/// <summary>Workspace (Project) store backed by SQLite.</summary>
public sealed class SqliteWorkspaceStore(
    IDbContextFactory<CapatazDbContext> factory,
    TimeProvider time) : IWorkspaceStore, IAsyncDisposable
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    // SQLite has a single writer anyway; one lock keeps writes consistent.
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public async Task<IReadOnlyList<WorkspaceSummary>> ListAsync(bool includeArchived = false, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var query = db.Workspaces.AsNoTracking();
        if (!includeArchived)
            query = query.Where(w => w.ArchivedAt == null);
        var workspaces = await query.ToListAsync(ct).ConfigureAwait(false);
        var ordered = workspaces.OrderByDescending(w => w.UpdatedAt).ToList();

        var ids = workspaces.Select(w => w.Id).ToList();
        var threadCounts = await db.ThreadMetadata.AsNoTracking()
            .Where(t => ids.Contains(t.WorkspaceId ?? "") && !t.Archived)
            .GroupBy(t => t.WorkspaceId)
            .Select(g => new { WorkspaceId = g.Key!, Count = g.Count() })
            .ToDictionaryAsync(x => x.WorkspaceId, x => x.Count, ct).ConfigureAwait(false);

        var itemCounts = await db.WorkspaceContextItems.AsNoTracking()
            .Where(i => ids.Contains(i.WorkspaceId))
            .GroupBy(i => i.WorkspaceId)
            .Select(g => new { WorkspaceId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.WorkspaceId, x => x.Count, ct).ConfigureAwait(false);

        return workspaces.Select(w => new WorkspaceSummary(
            new Workspace(
                w.Id,
                w.Name,
                w.Description,
                w.Icon,
                w.Color,
                w.RepoPath,
                w.DefaultBaseRef,
                w.Instructions,
                w.MemoryMode,
                w.DefaultWorker,
                w.DefaultModel,
                w.TestCommand,
                w.BuildCommand,
                w.AutoMerge,
                w.ArchivedAt,
                w.CreatedAt,
                w.UpdatedAt,
                string.IsNullOrWhiteSpace(w.InstructionsMode) ? WorkspaceInstructionsModes.Manual : w.InstructionsMode,
                w.PendingInstructions,
                w.PendingInstructionsReason,
                w.PendingInstructionsAt,
                w.PreviousInstructions,
                w.InstructionsUpdatedAt,
                w.JobsSinceInstructionsUpdate,
                string.IsNullOrWhiteSpace(w.DefaultMode) ? WorkspaceModes.Code : w.DefaultMode,
                DeserializeMcpServers(w.McpServersJson),
                DeserializeStarterPrompts(w.StarterPromptsJson),
                PauseOf(w)),
            threadCounts.GetValueOrDefault(w.Id, 0),
            itemCounts.GetValueOrDefault(w.Id, 0)
        )).ToList();
    }

    public async Task<WorkspaceDetail?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var ws = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, ct).ConfigureAwait(false);
        if (ws is null)
            return null;

        var items = await db.WorkspaceContextItems.AsNoTracking()
            .Where(i => i.WorkspaceId == id)
            .OrderByDescending(i => i.Pinned)
            .ThenBy(i => i.SortOrder)
            .ToListAsync(ct).ConfigureAwait(false);

        return new WorkspaceDetail(
            new Workspace(
                ws.Id,
                ws.Name,
                ws.Description,
                ws.Icon,
                ws.Color,
                ws.RepoPath,
                ws.DefaultBaseRef,
                ws.Instructions,
                ws.MemoryMode,
                ws.DefaultWorker,
                ws.DefaultModel,
                ws.TestCommand,
                ws.BuildCommand,
                ws.AutoMerge,
                ws.ArchivedAt,
                ws.CreatedAt,
                ws.UpdatedAt,
                ws.InstructionsMode,
                ws.PendingInstructions,
                ws.PendingInstructionsReason,
                ws.PendingInstructionsAt,
                ws.PreviousInstructions,
                ws.InstructionsUpdatedAt,
                ws.JobsSinceInstructionsUpdate,
                string.IsNullOrWhiteSpace(ws.DefaultMode) ? WorkspaceModes.Code : ws.DefaultMode,
                DeserializeMcpServers(ws.McpServersJson),
                DeserializeStarterPrompts(ws.StarterPromptsJson),
                PauseOf(ws)),
            items.Select(i => new WorkspaceContextItem(
                i.Id,
                i.WorkspaceId,
                i.Kind,
                i.Label,
                i.Value,
                i.Pinned,
                i.SortOrder,
                i.CreatedAt)).ToList());
    }

    public async Task<WorkspaceDetail> CreateAsync(WorkspaceUpsert input, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input.Name))
            throw new ArgumentException("Workspace name cannot be empty.", nameof(input.Name));

        var memoryMode = string.IsNullOrWhiteSpace(input.MemoryMode)
            ? WorkspaceMemoryModes.Inherit
            : input.MemoryMode;
        if (!WorkspaceMemoryModes.IsValid(memoryMode))
            throw new ArgumentException($"Invalid MemoryMode: {memoryMode}. Must be 'inherit' or 'project_only'.", nameof(input.MemoryMode));

        var now = _time.GetUtcNow();
        var id = Guid.CreateVersion7().ToString("N");

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var instructionsMode = string.IsNullOrWhiteSpace(input.InstructionsMode)
                ? WorkspaceInstructionsModes.Manual
                : input.InstructionsMode;
            if (!WorkspaceInstructionsModes.IsValid(instructionsMode))
                throw new ArgumentException($"Invalid InstructionsMode: {instructionsMode}. Must be 'manual', 'suggest', or 'auto'.", nameof(input.InstructionsMode));

            var record = new WorkspaceRecord
            {
                Id = id,
                Name = input.Name.Trim(),
                Description = input.Description?.Trim(),
                Icon = input.Icon?.Trim(),
                Color = input.Color?.Trim(),
                RepoPath = input.RepoPath?.Trim(),
                DefaultBaseRef = input.DefaultBaseRef?.Trim(),
                Instructions = input.Instructions?.Trim(),
                MemoryMode = memoryMode,
                DefaultWorker = input.DefaultWorker?.Trim(),
                DefaultModel = input.DefaultModel?.Trim(),
                TestCommand = input.TestCommand?.Trim(),
                BuildCommand = input.BuildCommand?.Trim(),
                AutoMerge = input.AutoMerge,
                ArchivedAt = input.Archived == true ? now : null,
                CreatedAt = now,
                UpdatedAt = now,
                InstructionsMode = instructionsMode,
                JobsSinceInstructionsUpdate = 0,
                DefaultMode = NormalizeMode(input.DefaultMode),
                McpServersJson = SerializeMcpServers(input.McpServers),
                StarterPromptsJson = SerializeStarterPrompts(input.StarterPrompts)
            };
            db.Workspaces.Add(record);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return await GetAsync(id, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("Failed to retrieve created workspace.");
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WorkspaceDetail?> UpdateAsync(string id, WorkspaceUpsert input, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var ws = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == id, ct).ConfigureAwait(false);
            if (ws is null)
                return null;

            var now = _time.GetUtcNow();

            if (!string.IsNullOrWhiteSpace(input.Name))
                ws.Name = input.Name.Trim();

            if (input.Description is not null)
                ws.Description = input.Description.Trim();

            if (input.Icon is not null)
                ws.Icon = input.Icon.Trim();

            if (input.Color is not null)
                ws.Color = input.Color.Trim();

            if (input.RepoPath is not null)
                ws.RepoPath = input.RepoPath.Trim();

            if (input.DefaultBaseRef is not null)
                ws.DefaultBaseRef = input.DefaultBaseRef.Trim();

            if (input.Instructions is not null)
                ws.Instructions = input.Instructions.Trim();

            if (input.MemoryMode is not null)
            {
                if (!WorkspaceMemoryModes.IsValid(input.MemoryMode))
                    throw new ArgumentException($"Invalid MemoryMode: {input.MemoryMode}. Must be 'inherit' or 'project_only'.", nameof(input.MemoryMode));
                ws.MemoryMode = input.MemoryMode;
            }

            if (input.DefaultWorker is not null)
                ws.DefaultWorker = input.DefaultWorker.Trim();

            if (input.DefaultModel is not null)
                ws.DefaultModel = input.DefaultModel.Trim();

            if (input.TestCommand is not null)
                ws.TestCommand = input.TestCommand.Trim();

            if (input.BuildCommand is not null)
                ws.BuildCommand = input.BuildCommand.Trim();

            if (input.DefaultMode is not null)
            {
                if (!WorkspaceModes.IsValid(input.DefaultMode))
                    throw new ArgumentException($"Invalid DefaultMode: {input.DefaultMode}. Must be 'code' or 'chat'.", nameof(input.DefaultMode));
                ws.DefaultMode = input.DefaultMode.Trim().ToLowerInvariant();
            }

            if (input.McpServers is not null)
                ws.McpServersJson = SerializeMcpServers(input.McpServers);

            // Absent keeps the stored phrases; an empty list clears them.
            if (input.StarterPrompts is not null)
                ws.StarterPromptsJson = SerializeStarterPrompts(input.StarterPrompts);

            if (input.AutoMerge.HasValue)
                ws.AutoMerge = input.AutoMerge;

            if (input.Archived == true && ws.ArchivedAt == null)
                ws.ArchivedAt = now;
            else if (input.Archived == false)
                ws.ArchivedAt = null;

            ws.UpdatedAt = now;

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return await GetAsync(id, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static WorkspacePause? PauseOf(WorkspaceRecord w) =>
        w.PausedAt is { } at ? new WorkspacePause(at, w.PauseReason, w.PausedUntil) : null;

    public async Task<WorkspaceDetail?> SetPauseAsync(string id, WorkspacePause? pause, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            if (await db.Workspaces.FirstOrDefaultAsync(w => w.Id == id, ct).ConfigureAwait(false) is not { } ws)
                return null;
            (ws.PausedAt, ws.PauseReason, ws.PausedUntil) = (pause?.At, pause?.Reason, pause?.Until);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return await GetAsync(id, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var ws = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == id, ct).ConfigureAwait(false);
            if (ws is null)
                return false;

            db.Workspaces.Remove(ws);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WorkspaceContextItem?> AddContextItemAsync(string workspaceId, WorkspaceContextItemCreate input, CancellationToken ct = default)
    {
        if (!WorkspaceContextKinds.IsValid(input.Kind))
            throw new ArgumentException($"Invalid Kind: {input.Kind}. Must be 'repo_path' or 'note'.", nameof(input.Kind));
        if (string.IsNullOrWhiteSpace(input.Label))
            throw new ArgumentException("Label cannot be empty.", nameof(input.Label));
        if (string.IsNullOrWhiteSpace(input.Value))
            throw new ArgumentException("Value cannot be empty.", nameof(input.Value));

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var ws = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == workspaceId, ct).ConfigureAwait(false);
            if (ws is null)
                return null;

            var maxSort = await db.WorkspaceContextItems
                .Where(i => i.WorkspaceId == workspaceId)
                .MaxAsync(i => (int?)i.SortOrder, ct).ConfigureAwait(false) ?? -1;

            var item = new WorkspaceContextItemRecord
            {
                Id = Guid.CreateVersion7().ToString("N"),
                WorkspaceId = workspaceId,
                Kind = input.Kind,
                Label = input.Label.Trim(),
                Value = input.Value.Trim(),
                Pinned = input.Pinned,
                SortOrder = input.SortOrder ?? (maxSort + 1),
                CreatedAt = _time.GetUtcNow()
            };
            db.WorkspaceContextItems.Add(item);
            ws.UpdatedAt = _time.GetUtcNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new WorkspaceContextItem(
                item.Id,
                item.WorkspaceId,
                item.Kind,
                item.Label,
                item.Value,
                item.Pinned,
                item.SortOrder,
                item.CreatedAt);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WorkspaceContextItem?> UpdateContextItemAsync(string workspaceId, string itemId, WorkspaceContextItemPatch patch, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var item = await db.WorkspaceContextItems
                .FirstOrDefaultAsync(i => i.Id == itemId && i.WorkspaceId == workspaceId, ct).ConfigureAwait(false);
            if (item is null)
                return null;

            if (patch.Label is not null)
            {
                if (string.IsNullOrWhiteSpace(patch.Label))
                    throw new ArgumentException("Label cannot be empty.", nameof(patch));
                item.Label = patch.Label.Trim();
            }

            // Only notes carry an editable free-form value; file/repo items keep their stored name.
            if (patch.Value is not null && item.Kind == WorkspaceContextKinds.Note)
            {
                if (string.IsNullOrWhiteSpace(patch.Value))
                    throw new ArgumentException("Value cannot be empty.", nameof(patch));
                item.Value = patch.Value.Trim();
            }

            if (patch.Pinned.HasValue)
                item.Pinned = patch.Pinned.Value;

            if (patch.SortOrder.HasValue)
                item.SortOrder = patch.SortOrder.Value;

            var ws = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == workspaceId, ct).ConfigureAwait(false);
            if (ws is not null)
                ws.UpdatedAt = _time.GetUtcNow();

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new WorkspaceContextItem(
                item.Id,
                item.WorkspaceId,
                item.Kind,
                item.Label,
                item.Value,
                item.Pinned,
                item.SortOrder,
                item.CreatedAt);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> RemoveContextItemAsync(string workspaceId, string itemId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var item = await db.WorkspaceContextItems
                .FirstOrDefaultAsync(i => i.Id == itemId && i.WorkspaceId == workspaceId, ct).ConfigureAwait(false);
            if (item is null)
                return false;

            db.WorkspaceContextItems.Remove(item);
            var ws = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == workspaceId, ct).ConfigureAwait(false);
            if (ws is not null)
                ws.UpdatedAt = _time.GetUtcNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WorkspaceDetail?> IncrementCompletedJobsAsync(string workspaceId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var ws = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == workspaceId, ct).ConfigureAwait(false);
            if (ws is null)
                return null;

            ws.JobsSinceInstructionsUpdate += 1;
            ws.UpdatedAt = _time.GetUtcNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return await GetAsync(workspaceId, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WorkspaceDetail?> SavePendingInstructionsAsync(string workspaceId, string instructions, string? reason, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var ws = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == workspaceId, ct).ConfigureAwait(false);
            if (ws is null)
                return null;

            ws.PendingInstructions = instructions;
            ws.PendingInstructionsReason = reason;
            ws.PendingInstructionsAt = _time.GetUtcNow();
            ws.UpdatedAt = _time.GetUtcNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return await GetAsync(workspaceId, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WorkspaceDetail?> ApplyInstructionsAsync(string workspaceId, string instructions, string? reason, bool clearPending, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var ws = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == workspaceId, ct).ConfigureAwait(false);
            if (ws is null)
                return null;

            ws.PreviousInstructions = ws.Instructions;
            ws.Instructions = instructions;
            ws.InstructionsUpdatedAt = _time.GetUtcNow();
            ws.JobsSinceInstructionsUpdate = 0;
            if (clearPending)
            {
                ws.PendingInstructions = null;
                ws.PendingInstructionsReason = null;
                ws.PendingInstructionsAt = null;
            }
            ws.UpdatedAt = _time.GetUtcNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return await GetAsync(workspaceId, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WorkspaceDetail?> AcceptPendingInstructionsAsync(string workspaceId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var ws = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == workspaceId, ct).ConfigureAwait(false);
            if (ws is null || ws.PendingInstructions is null)
                return null;

            ws.PreviousInstructions = ws.Instructions;
            ws.Instructions = ws.PendingInstructions;
            ws.InstructionsUpdatedAt = _time.GetUtcNow();
            ws.JobsSinceInstructionsUpdate = 0;
            ws.PendingInstructions = null;
            ws.PendingInstructionsReason = null;
            ws.PendingInstructionsAt = null;
            ws.UpdatedAt = _time.GetUtcNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return await GetAsync(workspaceId, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WorkspaceDetail?> DiscardPendingInstructionsAsync(string workspaceId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var ws = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == workspaceId, ct).ConfigureAwait(false);
            if (ws is null)
                return null;

            ws.PendingInstructions = null;
            ws.PendingInstructionsReason = null;
            ws.PendingInstructionsAt = null;
            ws.UpdatedAt = _time.GetUtcNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return await GetAsync(workspaceId, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WorkspaceDetail?> RevertInstructionsAsync(string workspaceId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var ws = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == workspaceId, ct).ConfigureAwait(false);
            if (ws is null)
                return null;

            var current = ws.Instructions;
            ws.Instructions = ws.PreviousInstructions;
            ws.PreviousInstructions = current;
            ws.InstructionsUpdatedAt = _time.GetUtcNow();
            ws.UpdatedAt = _time.GetUtcNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return await GetAsync(workspaceId, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _writeLock.Dispose();
    }

    private static string NormalizeMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return WorkspaceModes.Code;
        if (!WorkspaceModes.IsValid(value))
            throw new ArgumentException($"Invalid DefaultMode: {value}. Must be 'code' or 'chat'.", nameof(value));
        return value.Trim().ToLowerInvariant();
    }

    private static string? SerializeStarterPrompts(IReadOnlyList<WorkspaceStarterPrompt>? prompts)
    {
        if (WorkspaceStarterPrompt.Validate(prompts) is { } error)
            throw new ArgumentException(error, "starterPrompts");
        if (prompts is null || prompts.Count == 0)
            return null;
        return JsonSerializer.Serialize(prompts.Select(p => new WorkspaceStarterPrompt(p.Title.Trim(), p.Prompt.Trim())).ToList());
    }

    private static IReadOnlyList<WorkspaceStarterPrompt>? DeserializeStarterPrompts(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<List<WorkspaceStarterPrompt>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? SerializeMcpServers(IReadOnlyList<string>? servers)
    {
        if (servers is null)
            return null;
        var cleaned = servers
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return cleaned.Count == 0 ? null : JsonSerializer.Serialize(cleaned);
    }

    private static IReadOnlyList<string>? DeserializeMcpServers(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
