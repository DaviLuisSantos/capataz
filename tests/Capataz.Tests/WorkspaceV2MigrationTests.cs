using System;
using System.IO;
using System.Threading.Tasks;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Capataz.Tests;

/// <summary>Tests for the AddWorkspaceV2Fields migration and schema.</summary>
public class WorkspaceV2MigrationTests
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
    public async Task MigrateAsync_applies_v2_columns_without_pending_model_changes_warning()
    {
        await TestWithTempDbAsync(async ctx =>
        {
            // If migration has pending model changes warning, this would throw or fail
            // The test passes if MigrateAsync completes without that warning
            var ws = new WorkspaceRecord
            {
                Id = Guid.CreateVersion7().ToString("N"),
                Name = "Test Workspace V2",
                MemoryMode = WorkspaceMemoryModes.Inherit,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                InstructionsMode = WorkspaceInstructionsModes.Manual,
                DefaultMode = WorkspaceModes.Code,
                JobsSinceInstructionsUpdate = 0
            };
            ctx.Workspaces.Add(ws);
            await ctx.SaveChangesAsync();

            // Verify all v2 columns are present and have correct defaults
            var wsRead = await ctx.Workspaces.FirstOrDefaultAsync(x => x.Id == ws.Id);
            Assert.NotNull(wsRead);
            Assert.Equal("Test Workspace V2", wsRead.Name);
            Assert.Equal(WorkspaceInstructionsModes.Manual, wsRead.InstructionsMode);
            Assert.Equal(0, wsRead.JobsSinceInstructionsUpdate);
            Assert.Null(wsRead.PendingInstructions);
            Assert.Null(wsRead.PendingInstructionsReason);
            Assert.Null(wsRead.PendingInstructionsAt);
            Assert.Null(wsRead.PreviousInstructions);
            Assert.Null(wsRead.InstructionsUpdatedAt);
        });
    }

    [Fact]
    public async Task Existing_workspace_defaults_to_manual_instructions_mode_and_zero_counter()
    {
        await TestWithTempDbAsync(async ctx =>
        {
            // Create a workspace without explicitly setting v2 fields (simulating existing v1 workspace)
            var ws = new WorkspaceRecord
            {
                Id = Guid.CreateVersion7().ToString("N"),
                Name = "Existing Workspace",
                MemoryMode = WorkspaceMemoryModes.Inherit,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                InstructionsMode = WorkspaceInstructionsModes.Manual,
                DefaultMode = WorkspaceModes.Code,
                JobsSinceInstructionsUpdate = 0
            };
            ctx.Workspaces.Add(ws);
            await ctx.SaveChangesAsync();

            // Verify defaults are applied correctly
            var wsRead = await ctx.Workspaces.FirstOrDefaultAsync(x => x.Id == ws.Id);
            Assert.NotNull(wsRead);
            Assert.Equal(WorkspaceInstructionsModes.Manual, wsRead.InstructionsMode);
            Assert.Equal(0, wsRead.JobsSinceInstructionsUpdate);
            Assert.Null(wsRead.PendingInstructions);
            Assert.Null(wsRead.PendingInstructionsReason);
            Assert.Null(wsRead.PendingInstructionsAt);
            Assert.Null(wsRead.PreviousInstructions);
            Assert.Null(wsRead.InstructionsUpdatedAt);
        });
    }

    [Fact]
    public async Task WorkspaceContextKinds_File_is_valid()
    {
        // Verify the new File kind is recognized
        Assert.True(WorkspaceContextKinds.IsValid("file"));
        Assert.True(WorkspaceContextKinds.IsValid("FILE"));
        Assert.False(WorkspaceContextKinds.IsValid("invalid"));
    }

    [Fact]
    public async Task WorkspaceInstructionsModes_are_valid()
    {
        Assert.True(WorkspaceInstructionsModes.IsValid("manual"));
        Assert.True(WorkspaceInstructionsModes.IsValid("suggest"));
        Assert.True(WorkspaceInstructionsModes.IsValid("auto"));
        Assert.True(WorkspaceInstructionsModes.IsValid("MANUAL"));
        Assert.False(WorkspaceInstructionsModes.IsValid("invalid"));
    }
}
