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

/// <summary>Tests for SqliteWorkspaceStore.</summary>
public class WorkspaceStoreTests
{
    private static async Task<SqliteWorkspaceStore> CreateStoreAsync(string dbPath)
    {
        var options = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        var factory = new InMemoryDbContextFactory(options);
        await using var ctx = new CapatazDbContext(options);
        await ctx.Database.MigrateAsync();
        return Build.SqliteWorkspaceStore(factory);
    }

    private static string CreateTempDbFile()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}.db");
        return tempFile;
    }

    [Fact]
    public async Task Create_and_get_workspace_roundtrips_all_fields()
    {
        var tempFile = CreateTempDbFile();
        SqliteWorkspaceStore? store = null;
        try
        {
            store = await CreateStoreAsync(tempFile);
            var input = new WorkspaceUpsert(
                Name: "Test Project",
                Description: "A test project",
                Icon: "🚀",
                Color: "#ff0000",
                RepoPath: "/home/user/repo",
                DefaultBaseRef: "main",
                Instructions: "Follow these instructions",
                MemoryMode: WorkspaceMemoryModes.Inherit,
                DefaultWorker: "fake-worker",
                DefaultModel: "gpt-4",
                TestCommand: "dotnet test",
                BuildCommand: "dotnet build",
                AutoMerge: true,
                Archived: false);

            var created = await store.CreateAsync(input);
            Assert.NotNull(created);
            Assert.Equal("Test Project", created.Workspace.Name);
            Assert.Equal("A test project", created.Workspace.Description);
            Assert.Equal("🚀", created.Workspace.Icon);
            Assert.Equal("#ff0000", created.Workspace.Color);
            Assert.Equal("/home/user/repo", created.Workspace.RepoPath);
            Assert.Equal("main", created.Workspace.DefaultBaseRef);
            Assert.Equal("Follow these instructions", created.Workspace.Instructions);
            Assert.Equal(WorkspaceMemoryModes.Inherit, created.Workspace.MemoryMode);
            Assert.Equal("fake-worker", created.Workspace.DefaultWorker);
            Assert.Equal("gpt-4", created.Workspace.DefaultModel);
            Assert.Equal("dotnet test", created.Workspace.TestCommand);
            Assert.Equal("dotnet build", created.Workspace.BuildCommand);
            Assert.True(created.Workspace.AutoMerge);
            Assert.Null(created.Workspace.ArchivedAt);
            Assert.NotEqual(default, created.Workspace.CreatedAt);
            Assert.NotEqual(default, created.Workspace.UpdatedAt);

            var fetched = await store.GetAsync(created.Workspace.Id);
            Assert.NotNull(fetched);
            Assert.Equal(created.Workspace.Id, fetched.Workspace.Id);
            Assert.Equal(created.Workspace.Name, fetched.Workspace.Name);
        }
        finally
        {
            if (store is not null) await store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task Create_normalizes_default_mode_and_mcp_servers()
    {
        var tempFile = CreateTempDbFile();
        SqliteWorkspaceStore? store = null;
        try
        {
            store = await CreateStoreAsync(tempFile);

            var created = await store.CreateAsync(new WorkspaceUpsert(
                Name: "Chat Project",
                DefaultMode: "Chat",
                McpServers: [" greet ", "echo", "GREET", " ", "echo"]));
            Assert.Equal(WorkspaceModes.Chat, created.Workspace.DefaultMode);
            Assert.Equal(["greet", "echo"], created.Workspace.McpServers);

            var fetched = await store.GetAsync(created.Workspace.Id);
            Assert.NotNull(fetched);
            Assert.Equal(WorkspaceModes.Chat, fetched.Workspace.DefaultMode);
            Assert.Equal(["greet", "echo"], fetched.Workspace.McpServers);

            // An invalid mode is refused.
            await Assert.ThrowsAsync<ArgumentException>(() => store.CreateAsync(new WorkspaceUpsert(
                Name: "Bad", DefaultMode: "bogus")));

            // Omitted: code mode and no servers.
            var plain = await store.CreateAsync(new WorkspaceUpsert(Name: "Plain"));
            Assert.Equal(WorkspaceModes.Code, plain.Workspace.DefaultMode);
            Assert.Null(plain.Workspace.McpServers);

            // Update replaces both fields.
            await store.UpdateAsync(created.Workspace.Id, new WorkspaceUpsert("Chat Project")
            {
                DefaultMode = "code",
                McpServers = ["solo"],
            });
            var updated = await store.GetAsync(created.Workspace.Id);
            Assert.NotNull(updated);
            Assert.Equal(WorkspaceModes.Code, updated.Workspace.DefaultMode);
            Assert.Equal(["solo"], updated.Workspace.McpServers);
        }
        finally
        {
            if (store is not null) await store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task List_filters_archived_and_counts_active_threads_and_items()
    {
        var tempFile = CreateTempDbFile();
        SqliteWorkspaceStore? store = null;
        try
        {
            store = await CreateStoreAsync(tempFile);

            var ws1 = await store.CreateAsync(new WorkspaceUpsert("Active Project"));
            var ws2 = await store.CreateAsync(new WorkspaceUpsert("Archived Project"));
            await store.UpdateAsync(ws2.Workspace.Id, new WorkspaceUpsert("Archived Project") { Archived = true });

            await store.AddContextItemAsync(ws1.Workspace.Id, new WorkspaceContextItemCreate(WorkspaceContextKinds.Note, "Note 1", "Content 1"));
            await store.AddContextItemAsync(ws1.Workspace.Id, new WorkspaceContextItemCreate(WorkspaceContextKinds.Note, "Note 2", "Content 2"));

            // Add thread metadata for ws1
            var options = new DbContextOptionsBuilder<CapatazDbContext>()
                .UseSqlite($"Data Source={tempFile}")
                .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
                .Options;
            await using var ctx = new CapatazDbContext(options);
            ctx.ThreadMetadata.Add(new ThreadMetadataRecord
            {
                RootJobId = Guid.CreateVersion7().ToString("N"),
                WorkspaceId = ws1.Workspace.Id,
                Title = "Thread 1",
                Pinned = false,
                Archived = false,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await ctx.SaveChangesAsync();

            // List without archived
            var list = await store.ListAsync(includeArchived: false);
            Assert.Single(list);
            Assert.Equal("Active Project", list[0].Workspace.Name);
            Assert.Equal(1, list[0].ActiveThreads);
            Assert.Equal(2, list[0].ContextItemCount);

            // List with archived
            var listWithArchived = await store.ListAsync(includeArchived: true);
            Assert.Equal(2, listWithArchived.Count);
        }
        finally
        {
            if (store is not null) await store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task Update_changes_instructions_memory_mode_and_archive_state()
    {
        var tempFile = CreateTempDbFile();
        SqliteWorkspaceStore? store = null;
        try
        {
            store = await CreateStoreAsync(tempFile);
            var created = await store.CreateAsync(new WorkspaceUpsert("Test") { Instructions = "Old", MemoryMode = WorkspaceMemoryModes.Inherit });

            var updated = await store.UpdateAsync(created.Workspace.Id, new WorkspaceUpsert("Test Updated")
            {
                Instructions = "New instructions",
                MemoryMode = WorkspaceMemoryModes.ProjectOnly,
                Archived = true
            });
            Assert.NotNull(updated);
            Assert.Equal("Test Updated", updated.Workspace.Name);
            Assert.Equal("New instructions", updated.Workspace.Instructions);
            Assert.Equal(WorkspaceMemoryModes.ProjectOnly, updated.Workspace.MemoryMode);
            Assert.NotNull(updated.Workspace.ArchivedAt);

            // Unarchive
            var unarchived = await store.UpdateAsync(created.Workspace.Id, new WorkspaceUpsert("Test Updated") { Archived = false });
            Assert.NotNull(unarchived);
            Assert.Null(unarchived.Workspace.ArchivedAt);
        }
        finally
        {
            if (store is not null) await store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task Add_and_remove_context_items_orders_pinned_and_sort_order()
    {
        var tempFile = CreateTempDbFile();
        SqliteWorkspaceStore? store = null;
        try
        {
            store = await CreateStoreAsync(tempFile);
            var ws = await store.CreateAsync(new WorkspaceUpsert("Test"));

            var item1 = await store.AddContextItemAsync(ws.Workspace.Id, new WorkspaceContextItemCreate(WorkspaceContextKinds.Note, "Note 1", "Content 1", Pinned: false));
            var item2 = await store.AddContextItemAsync(ws.Workspace.Id, new WorkspaceContextItemCreate(WorkspaceContextKinds.Note, "Note 2", "Content 2", Pinned: true));
            var item3 = await store.AddContextItemAsync(ws.Workspace.Id, new WorkspaceContextItemCreate(WorkspaceContextKinds.RepoPath, "Repo file", "src/main.cs", Pinned: false, SortOrder: 5));

            var detail = await store.GetAsync(ws.Workspace.Id);
            Assert.NotNull(detail);
            Assert.Equal(3, detail.ContextItems.Count);

            // Pinned first, then SortOrder
            Assert.Equal("Note 2", detail.ContextItems[0].Label); // Pinned
            Assert.Equal("Note 1", detail.ContextItems[1].Label); // SortOrder 0
            Assert.Equal("Repo file", detail.ContextItems[2].Label); // SortOrder 5

            // Remove item2
            var removed = await store.RemoveContextItemAsync(ws.Workspace.Id, item2.Id);
            Assert.True(removed);

            detail = await store.GetAsync(ws.Workspace.Id);
            Assert.Equal(2, detail.ContextItems.Count);
            Assert.Equal("Note 1", detail.ContextItems[0].Label);
            Assert.Equal("Repo file", detail.ContextItems[1].Label);
        }
        finally
        {
            if (store is not null) await store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task Update_context_item_changes_label_value_pinned_and_sort_order()
    {
        var tempFile = CreateTempDbFile();
        SqliteWorkspaceStore? store = null;
        try
        {
            store = await CreateStoreAsync(tempFile);
            var ws = await store.CreateAsync(new WorkspaceUpsert("Test"));

            var note = await store.AddContextItemAsync(ws.Workspace.Id, new WorkspaceContextItemCreate(
                WorkspaceContextKinds.Note, "Old note", "Old value", Pinned: false, SortOrder: 1));
            var repo = await store.AddContextItemAsync(ws.Workspace.Id, new WorkspaceContextItemCreate(
                WorkspaceContextKinds.RepoPath, "Repo", "src/main.cs", Pinned: false, SortOrder: 2));
            Assert.NotNull(note);
            Assert.NotNull(repo);

            var updated = await store.UpdateContextItemAsync(ws.Workspace.Id, note.Id,
                new WorkspaceContextItemPatch(Label: "New note", Value: "New value", Pinned: true, SortOrder: 7));
            Assert.NotNull(updated);
            Assert.Equal("New note", updated.Label);
            Assert.Equal("New value", updated.Value);
            Assert.True(updated.Pinned);
            Assert.Equal(7, updated.SortOrder);

            // Persisted, and the pinned item now sorts first.
            var detail = await store.GetAsync(ws.Workspace.Id);
            Assert.NotNull(detail);
            Assert.Equal("New note", detail.ContextItems[0].Label);
            Assert.Equal("Repo", detail.ContextItems[1].Label);

            // Omitted patch fields are unchanged; value is ignored for non-note items.
            var repoUpdated = await store.UpdateContextItemAsync(ws.Workspace.Id, repo.Id,
                new WorkspaceContextItemPatch(Value: "ignored"));
            Assert.NotNull(repoUpdated);
            Assert.Equal("Repo", repoUpdated.Label);
            Assert.Equal("src/main.cs", repoUpdated.Value);
            Assert.False(repoUpdated.Pinned);
            Assert.Equal(2, repoUpdated.SortOrder);

            // Unknown item returns null.
            Assert.Null(await store.UpdateContextItemAsync(ws.Workspace.Id, "missing", new WorkspaceContextItemPatch(Label: "x")));
        }
        finally
        {
            if (store is not null) await store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task Delete_workspace_preserves_threads_with_null_workspace()
    {
        var tempFile = CreateTempDbFile();
        SqliteWorkspaceStore? store = null;
        try
        {
            store = await CreateStoreAsync(tempFile);
            var ws = await store.CreateAsync(new WorkspaceUpsert("Test Project"));

            var options = new DbContextOptionsBuilder<CapatazDbContext>()
                .UseSqlite($"Data Source={tempFile}")
                .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
                .Options;
            await using var ctx = new CapatazDbContext(options);
            var threadId = Guid.CreateVersion7().ToString("N");
            ctx.ThreadMetadata.Add(new ThreadMetadataRecord
            {
                RootJobId = threadId,
                WorkspaceId = ws.Workspace.Id,
                Title = "Test Thread",
                Pinned = false,
                Archived = false,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await ctx.SaveChangesAsync();

            var deleted = await store.DeleteAsync(ws.Workspace.Id);
            Assert.True(deleted);

            // Thread metadata should have WorkspaceId = null
            await using var ctx2 = new CapatazDbContext(options);
            var thread = await ctx2.ThreadMetadata.FirstOrDefaultAsync(t => t.RootJobId == threadId);
            Assert.NotNull(thread);
            Assert.Null(thread.WorkspaceId);
        }
        finally
        {
            if (store is not null) await store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
}

// Simple in-memory factory for testing
internal sealed class InMemoryDbContextFactory(DbContextOptions<CapatazDbContext> options) : IDbContextFactory<CapatazDbContext>
{
    private readonly DbContextOptions<CapatazDbContext> _options = options;

    public ValueTask<CapatazDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        => new(new CapatazDbContext(_options));

    public CapatazDbContext CreateDbContext()
        => new CapatazDbContext(_options);
}
