using Capataz.Tests.Support;
using System;
using System.IO;
using System.Threading.Tasks;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Capataz.Tests;

/// <summary>Tests for workspace-scoped memory (inherit vs project_only).</summary>
public class WorkspaceMemoryTests
{
    private static async Task<(SqliteRepoMemoryStore store, SqliteWorkspaceStore wsStore)> CreateStoresAsync(string dbPath)
    {
        var options = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        var factory = new InMemoryDbContextFactory(options);
        await using var ctx = new CapatazDbContext(options);
        await ctx.Database.MigrateAsync();
        var memStore = new SqliteRepoMemoryStore(factory);
        var wsStore = Build.SqliteWorkspaceStore(factory);
        return (memStore, wsStore);
    }

    private static string CreateTempDbFile()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}.db");
        return tempFile;
    }

    [Fact]
    public async Task ProjectOnly_mode_returns_only_memories_of_that_workspace()
    {
        var tempFile = CreateTempDbFile();
        SqliteRepoMemoryStore? memStore = null;
        SqliteWorkspaceStore? wsStore = null;
        try
        {
            (memStore, wsStore) = await CreateStoresAsync(tempFile);

            // Create two workspaces
            var ws1 = await wsStore.CreateAsync(new WorkspaceUpsert("Workspace 1") { MemoryMode = WorkspaceMemoryModes.ProjectOnly });
            var ws2 = await wsStore.CreateAsync(new WorkspaceUpsert("Workspace 2") { MemoryMode = WorkspaceMemoryModes.ProjectOnly });

            var now = DateTimeOffset.UtcNow;
            var repoKey = "test/repo";

            // Add memories for ws1 (same file so both match the query)
            // Different subjects: opposite lessons about the same one would supersede each other.
            await memStore.AddAsync(new RepoMemoryItem(repoKey, "positive", "ws1 lesson 1 parser", ["file1.cs"], "job1", now, now.AddDays(30), ws1.Workspace.Id), CancellationToken.None);
            await memStore.AddAsync(new RepoMemoryItem(repoKey, "negative", "ws1 lesson 2 billing", ["file1.cs"], "job2", now, now.AddDays(30), ws1.Workspace.Id), CancellationToken.None);

            // Add memories for ws2
            await memStore.AddAsync(new RepoMemoryItem(repoKey, "positive", "ws2 lesson 1", ["file2.cs"], "job3", now, now.AddDays(30), ws2.Workspace.Id), CancellationToken.None);

            // Add global memories (no workspace)
            await memStore.AddAsync(new RepoMemoryItem(repoKey, "positive", "global lesson", ["file1.cs"], "job4", now, now.AddDays(30), null), CancellationToken.None);

            // Query with project_only mode for ws1
            var results = await memStore.RelevantAsync(repoKey, "test", ["file1.cs"], 10, now.AddDays(1), ws1.Workspace.Id, WorkspaceMemoryModes.ProjectOnly, CancellationToken.None);

            Assert.Equal(2, results.Count);
            Assert.All(results, r => Assert.Equal(ws1.Workspace.Id, r.WorkspaceId));
            Assert.Contains(results, r => r.Text == "ws1 lesson 1 parser");
            Assert.Contains(results, r => r.Text == "ws1 lesson 2 billing");
            Assert.DoesNotContain(results, r => r.Text == "ws2 lesson 1");
            Assert.DoesNotContain(results, r => r.Text == "global lesson");
        }
        finally
        {
            if (memStore is not null) await memStore.DisposeAsync();
            if (wsStore is not null) await wsStore.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task Inherit_mode_returns_global_and_workspace_memories_but_not_other_workspaces()
    {
        var tempFile = CreateTempDbFile();
        SqliteRepoMemoryStore? memStore = null;
        SqliteWorkspaceStore? wsStore = null;
        try
        {
            (memStore, wsStore) = await CreateStoresAsync(tempFile);

            var ws1 = await wsStore.CreateAsync(new WorkspaceUpsert("Workspace 1") { MemoryMode = WorkspaceMemoryModes.Inherit });
            var ws2 = await wsStore.CreateAsync(new WorkspaceUpsert("Workspace 2") { MemoryMode = WorkspaceMemoryModes.Inherit });

            var now = DateTimeOffset.UtcNow;
            var repoKey = "test/repo";

            // Add memories for ws1 (same file so both match the query)
            await memStore.AddAsync(new RepoMemoryItem(repoKey, "positive", "ws1 lesson 1", ["file1.cs"], "job1", now, now.AddDays(30), ws1.Workspace.Id), CancellationToken.None);

            // Add memories for ws2
            await memStore.AddAsync(new RepoMemoryItem(repoKey, "positive", "ws2 lesson 1", ["file2.cs"], "job2", now, now.AddDays(30), ws2.Workspace.Id), CancellationToken.None);

            // Add global memories (no workspace) - include both files so both queries match
            await memStore.AddAsync(new RepoMemoryItem(repoKey, "positive", "global lesson", ["file1.cs", "file2.cs"], "job3", now, now.AddDays(30), null), CancellationToken.None);

            // Query with inherit mode for ws1
            var results = await memStore.RelevantAsync(repoKey, "test", ["file1.cs"], 10, now.AddDays(1), ws1.Workspace.Id, WorkspaceMemoryModes.Inherit, CancellationToken.None);

            Assert.Equal(2, results.Count);
            Assert.Contains(results, r => r.Text == "ws1 lesson 1");
            Assert.Contains(results, r => r.Text == "global lesson");
            Assert.DoesNotContain(results, r => r.Text == "ws2 lesson 1");

            // Query with inherit mode for ws2
            var results2 = await memStore.RelevantAsync(repoKey, "test", ["file2.cs"], 10, now.AddDays(1), ws2.Workspace.Id, WorkspaceMemoryModes.Inherit, CancellationToken.None);

            Assert.Equal(2, results2.Count);
            Assert.Contains(results2, r => r.Text == "ws2 lesson 1");
            Assert.Contains(results2, r => r.Text == "global lesson");
            Assert.DoesNotContain(results2, r => r.Text == "ws1 lesson 1");
        }
        finally
        {
            if (memStore is not null) await memStore.DisposeAsync();
            if (wsStore is not null) await wsStore.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task Global_job_does_not_read_workspace_scoped_memories()
    {
        var tempFile = CreateTempDbFile();
        SqliteRepoMemoryStore? memStore = null;
        SqliteWorkspaceStore? wsStore = null;
        try
        {
            (memStore, wsStore) = await CreateStoresAsync(tempFile);

            var ws1 = await wsStore.CreateAsync(new WorkspaceUpsert("Workspace 1") { MemoryMode = WorkspaceMemoryModes.ProjectOnly });

            var now = DateTimeOffset.UtcNow;
            var repoKey = "test/repo";

            // Add workspace-scoped memories (same file as global so it would match if not filtered)
            await memStore.AddAsync(new RepoMemoryItem(repoKey, "positive", "ws1 lesson", ["file2.cs"], "job1", now, now.AddDays(30), ws1.Workspace.Id), CancellationToken.None);

            // Add global memories
            await memStore.AddAsync(new RepoMemoryItem(repoKey, "positive", "global lesson", ["file2.cs"], "job2", now, now.AddDays(30), null), CancellationToken.None);

            // Query without workspace (global job)
            var results = await memStore.RelevantAsync(repoKey, "test", ["file2.cs"], 10, now.AddDays(1), null, WorkspaceMemoryModes.Inherit, CancellationToken.None);

            Assert.Single(results);
            Assert.Equal("global lesson", results[0].Text);
            Assert.Null(results[0].WorkspaceId);
        }
        finally
        {
            if (memStore is not null) await memStore.DisposeAsync();
            if (wsStore is not null) await wsStore.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
}