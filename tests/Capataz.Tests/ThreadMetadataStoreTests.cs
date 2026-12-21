using Capataz.Tests.Support;
using System;
using System.IO;
using System.Threading.Tasks;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Capataz.Tests;

/// <summary>Tests for SqliteThreadMetadataStore.</summary>
public class ThreadMetadataStoreTests
{
    private static async Task<(SqliteThreadMetadataStore store, SqliteWorkspaceStore wsStore)> CreateStoresAsync(string dbPath)
    {
        var options = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        var factory = new InMemoryDbContextFactory(options);
        await using var ctx = new CapatazDbContext(options);
        await ctx.Database.MigrateAsync();
        var threadStore = Build.SqliteThreadMetadataStore(factory);
        var wsStore = Build.SqliteWorkspaceStore(factory);
        return (threadStore, wsStore);
    }

    private static string CreateTempDbFile()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}.db");
        return tempFile;
    }

    [Fact]
    public async Task Ensure_creates_metadata_idempotently()
    {
        var tempFile = CreateTempDbFile();
        SqliteThreadMetadataStore? threadStore = null;
        SqliteWorkspaceStore? wsStore = null;
        try
        {
            (threadStore, wsStore) = await CreateStoresAsync(tempFile);
            var ws = await wsStore.CreateAsync(new WorkspaceUpsert("Test Workspace"));
            var rootJobId = Guid.CreateVersion7().ToString("N");

            var first = await threadStore.EnsureAsync(rootJobId, workspaceId: ws.Workspace.Id, summaryCheckpoint: "checkpoint-1");
            Assert.Equal(rootJobId, first.RootJobId);
            Assert.Equal(ws.Workspace.Id, first.WorkspaceId);
            Assert.Equal("checkpoint-1", first.SummaryCheckpoint);
            Assert.False(first.Pinned);
            Assert.False(first.Archived);
            Assert.Null(first.Title);

            // Second call should preserve existing values
            var second = await threadStore.EnsureAsync(rootJobId, workspaceId: "ws-2", summaryCheckpoint: "checkpoint-2");
            Assert.Equal(rootJobId, second.RootJobId);
            Assert.Equal(ws.Workspace.Id, second.WorkspaceId); // Preserved
            Assert.Equal("checkpoint-1", second.SummaryCheckpoint); // Preserved
        }
        finally
        {
            if (threadStore is not null) await threadStore.DisposeAsync();
            if (wsStore is not null) await wsStore.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task Concurrent_patches_on_a_new_thread_both_apply()
    {
        var tempFile = CreateTempDbFile();
        SqliteThreadMetadataStore? threadStore = null;
        SqliteWorkspaceStore? wsStore = null;
        try
        {
            (threadStore, wsStore) = await CreateStoresAsync(tempFile);
            var ws = await wsStore.CreateAsync(new WorkspaceUpsert("Race"));
            var rootJobId = Guid.CreateVersion7().ToString("N");

            // The title service and a PATCH from the UI both find no row and would both insert.
            await Task.WhenAll(
                Task.Run(() => threadStore.PatchAsync(rootJobId, new ThreadMetadataPatch(Title: "Title"))),
                Task.Run(() => threadStore.PatchAsync(rootJobId, new ThreadMetadataPatch(WorkspaceId: ws.Workspace.Id))));

            var thread = await threadStore.GetAsync(rootJobId);
            Assert.Equal("Title", thread!.Title);
            Assert.Equal(ws.Workspace.Id, thread.WorkspaceId);
        }
        finally
        {
            if (threadStore is not null) await threadStore.DisposeAsync();
            if (wsStore is not null) await wsStore.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task Patch_creates_missing_row_and_sets_title_pinned_archived()
    {
        var tempFile = CreateTempDbFile();
        SqliteThreadMetadataStore? threadStore = null;
        SqliteWorkspaceStore? wsStore = null;
        try
        {
            (threadStore, wsStore) = await CreateStoresAsync(tempFile);
            var ws = await wsStore.CreateAsync(new WorkspaceUpsert("Test Workspace"));
            var rootJobId = Guid.CreateVersion7().ToString("N");

            var patched = await threadStore.PatchAsync(rootJobId, new ThreadMetadataPatch
            {
                WorkspaceId = ws.Workspace.Id,
                Title = "My Session",
                Pinned = true,
                Archived = false,
                SummaryCheckpoint = "summary"
            });

            Assert.Equal(rootJobId, patched.RootJobId);
            Assert.Equal(ws.Workspace.Id, patched.WorkspaceId);
            Assert.Equal("My Session", patched.Title);
            Assert.True(patched.Pinned);
            Assert.False(patched.Archived);
            Assert.Equal("summary", patched.SummaryCheckpoint);
        }
        finally
        {
            if (threadStore is not null) await threadStore.DisposeAsync();
            if (wsStore is not null) await wsStore.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task Moving_between_workspaces_records_moved_from_workspace_id()
    {
        var tempFile = CreateTempDbFile();
        SqliteThreadMetadataStore? threadStore = null;
        SqliteWorkspaceStore? wsStore = null;
        try
        {
            (threadStore, wsStore) = await CreateStoresAsync(tempFile);
            var ws1 = await wsStore.CreateAsync(new WorkspaceUpsert("Workspace 1"));
            var ws2 = await wsStore.CreateAsync(new WorkspaceUpsert("Workspace 2"));
            var ws3 = await wsStore.CreateAsync(new WorkspaceUpsert("Workspace 3"));
            var rootJobId = Guid.CreateVersion7().ToString("N");

            // Create with first workspace
            await threadStore.PatchAsync(rootJobId, new ThreadMetadataPatch { WorkspaceId = ws1.Workspace.Id });

            // Move to second workspace
            var moved = await threadStore.PatchAsync(rootJobId, new ThreadMetadataPatch { WorkspaceId = ws2.Workspace.Id });

            Assert.Equal(ws2.Workspace.Id, moved.WorkspaceId);
            Assert.Equal(ws1.Workspace.Id, moved.MovedFromWorkspaceId);

            // Move again to third workspace
            var movedAgain = await threadStore.PatchAsync(rootJobId, new ThreadMetadataPatch { WorkspaceId = ws3.Workspace.Id });
            Assert.Equal(ws3.Workspace.Id, movedAgain.WorkspaceId);
            Assert.Equal(ws2.Workspace.Id, movedAgain.MovedFromWorkspaceId);
        }
        finally
        {
            if (threadStore is not null) await threadStore.DisposeAsync();
            if (wsStore is not null) await wsStore.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task ClearWorkspace_detaches_thread_to_null()
    {
        var tempFile = CreateTempDbFile();
        SqliteThreadMetadataStore? threadStore = null;
        SqliteWorkspaceStore? wsStore = null;
        try
        {
            (threadStore, wsStore) = await CreateStoresAsync(tempFile);
            var ws = await wsStore.CreateAsync(new WorkspaceUpsert("Test Workspace"));
            var rootJobId = Guid.CreateVersion7().ToString("N");

            await threadStore.PatchAsync(rootJobId, new ThreadMetadataPatch { WorkspaceId = ws.Workspace.Id });
            var cleared = await threadStore.PatchAsync(rootJobId, new ThreadMetadataPatch { ClearWorkspace = true });

            Assert.Null(cleared.WorkspaceId);
            Assert.Equal(ws.Workspace.Id, cleared.MovedFromWorkspaceId);
        }
        finally
        {
            if (threadStore is not null) await threadStore.DisposeAsync();
            if (wsStore is not null) await wsStore.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task Moving_to_unknown_workspace_throws_KeyNotFoundException()
    {
        var tempFile = CreateTempDbFile();
        SqliteThreadMetadataStore? threadStore = null;
        SqliteWorkspaceStore? wsStore = null;
        try
        {
            (threadStore, wsStore) = await CreateStoresAsync(tempFile);
            var ws = await wsStore.CreateAsync(new WorkspaceUpsert("Test Workspace"));
            var rootJobId = Guid.CreateVersion7().ToString("N");

            await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
            {
                await threadStore.PatchAsync(rootJobId, new ThreadMetadataPatch { WorkspaceId = "non-existent" });
            });
        }
        finally
        {
            if (threadStore is not null) await threadStore.DisposeAsync();
            if (wsStore is not null) await wsStore.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
}