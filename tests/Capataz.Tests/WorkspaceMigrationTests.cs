using System;
using System.IO;
using System.Threading.Tasks;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Capataz.Tests;

/// <summary>Tests for the AddWorkspacesAndThreads migration and schema.</summary>
public class WorkspaceMigrationTests
{
    private static async Task TestWithTempDbAsync(Func<CapatazDbContext, Task> testAction)
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<CapatazDbContext>()
                .UseSqlite($"Data Source={tempFile}")
                .Options;
            await using var ctx = new CapatazDbContext(options);
            await ctx.Database.MigrateAsync();
            await testAction(ctx);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                try { File.Delete(tempFile); } catch { /* ignore */ }
            }
        }
    }

    [Fact]
    public async Task MigrateAsync_creates_workspace_tables_and_repo_memory_column()
    {
        await TestWithTempDbAsync(async ctx =>
        {
            // Verify tables exist by inserting and reading records
            var ws = new WorkspaceRecord
            {
                Id = Guid.CreateVersion7().ToString("N"),
                Name = "Test Workspace",
                MemoryMode = WorkspaceMemoryModes.Inherit,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                InstructionsMode = WorkspaceInstructionsModes.Manual,
                DefaultMode = WorkspaceModes.Code,
                JobsSinceInstructionsUpdate = 0
            };
            ctx.Workspaces.Add(ws);
            await ctx.SaveChangesAsync();

            var ctxItem = new WorkspaceContextItemRecord
            {
                Id = Guid.CreateVersion7().ToString("N"),
                WorkspaceId = ws.Id,
                Kind = WorkspaceContextKinds.Note,
                Label = "Test Note",
                Value = "Note content",
                Pinned = false,
                SortOrder = 0,
                CreatedAt = DateTimeOffset.UtcNow
            };
            ctx.WorkspaceContextItems.Add(ctxItem);
            await ctx.SaveChangesAsync();

            var threadMeta = new ThreadMetadataRecord
            {
                RootJobId = Guid.CreateVersion7().ToString("N"),
                WorkspaceId = ws.Id,
                Title = "Test Thread",
                Pinned = false,
                Archived = false,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            ctx.ThreadMetadata.Add(threadMeta);
            await ctx.SaveChangesAsync();

            var repoMem = new RepoMemoryRecord
            {
                RepoKey = "test/repo",
                Polarity = "positive",
                Text = "Learned something",
                FilesJson = "[]",
                SourceJobId = Guid.CreateVersion7().ToString("N"),
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
                WorkspaceId = ws.Id
            };
            ctx.RepoMemories.Add(repoMem);
            await ctx.SaveChangesAsync();

            // Verify reads
            var wsRead = await ctx.Workspaces.FirstOrDefaultAsync(x => x.Id == ws.Id);
            Assert.NotNull(wsRead);
            Assert.Equal("Test Workspace", wsRead.Name);

            var itemRead = await ctx.WorkspaceContextItems.FirstOrDefaultAsync(x => x.Id == ctxItem.Id);
            Assert.NotNull(itemRead);
            Assert.Equal("Test Note", itemRead.Label);

            var threadRead = await ctx.ThreadMetadata.FirstOrDefaultAsync(x => x.RootJobId == threadMeta.RootJobId);
            Assert.NotNull(threadRead);
            Assert.Equal(ws.Id, threadRead.WorkspaceId);

            var memRead = await ctx.RepoMemories.FirstOrDefaultAsync(x => x.Id == repoMem.Id);
            Assert.NotNull(memRead);
            Assert.Equal(ws.Id, memRead.WorkspaceId);
        });
    }

    [Fact]
    public async Task Deleting_workspace_cascades_context_items_and_nulls_thread_workspace()
    {
        await TestWithTempDbAsync(async ctx =>
        {
            var ws = new WorkspaceRecord
            {
                Id = Guid.CreateVersion7().ToString("N"),
                Name = "Test Workspace",
                MemoryMode = WorkspaceMemoryModes.Inherit,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                InstructionsMode = WorkspaceInstructionsModes.Manual,
                DefaultMode = WorkspaceModes.Code,
                JobsSinceInstructionsUpdate = 0
            };
            ctx.Workspaces.Add(ws);

            var ctxItem = new WorkspaceContextItemRecord
            {
                Id = Guid.CreateVersion7().ToString("N"),
                WorkspaceId = ws.Id,
                Kind = WorkspaceContextKinds.Note,
                Label = "Test Note",
                Value = "Note content",
                Pinned = false,
                SortOrder = 0,
                CreatedAt = DateTimeOffset.UtcNow
            };
            ctx.WorkspaceContextItems.Add(ctxItem);

            var threadMeta = new ThreadMetadataRecord
            {
                RootJobId = Guid.CreateVersion7().ToString("N"),
                WorkspaceId = ws.Id,
                Title = "Test Thread",
                Pinned = false,
                Archived = false,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            ctx.ThreadMetadata.Add(threadMeta);

            await ctx.SaveChangesAsync();

            // Delete workspace
            ctx.Workspaces.Remove(ws);
            await ctx.SaveChangesAsync();
            ctx.ChangeTracker.Clear();

            // Context items should be cascade deleted
            var itemsRemaining = await ctx.WorkspaceContextItems.CountAsync(x => x.WorkspaceId == ws.Id);
            Assert.Equal(0, itemsRemaining);

            // Thread metadata should have WorkspaceId set to null (SET NULL)
            var threadRead = await ctx.ThreadMetadata.FirstOrDefaultAsync(x => x.RootJobId == threadMeta.RootJobId);
            Assert.NotNull(threadRead);
            Assert.Null(threadRead.WorkspaceId);
        });
    }

    [Fact]
    public async Task Events_table_remains_append_only_while_workspaces_are_mutable()
    {
        await TestWithTempDbAsync(async ctx =>
        {
            // Insert an event
            var evt = new EventRecord
            {
                TaskId = "test-job-1",
                Seq = 1,
                Type = "job.created",
                OccurredAt = DateTimeOffset.UtcNow,
                Payload = "{}",
                JobId = "test-job-1"
            };
            ctx.Events.Add(evt);
            await ctx.SaveChangesAsync();

            // Update workspace - should work (mutable)
            var ws = new WorkspaceRecord
            {
                Id = Guid.CreateVersion7().ToString("N"),
                Name = "Test Workspace",
                MemoryMode = WorkspaceMemoryModes.Inherit,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                InstructionsMode = WorkspaceInstructionsModes.Manual,
                DefaultMode = WorkspaceModes.Code,
                JobsSinceInstructionsUpdate = 0
            };
            ctx.Workspaces.Add(ws);
            await ctx.SaveChangesAsync();

            ws.Name = "Updated Name";
            ws.UpdatedAt = DateTimeOffset.UtcNow;
            await ctx.SaveChangesAsync();

            // Delete workspace - should work (mutable)
            ctx.Workspaces.Remove(ws);
            await ctx.SaveChangesAsync();

            // Try to update event - should throw InvalidOperationException
            var evtRead = await ctx.Events.FirstAsync(x => x.TaskId == "test-job-1");
            evtRead.Payload = "{\"modified\": true}";

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await ctx.SaveChangesAsync();
            });
        });
    }
}
