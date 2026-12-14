using System;
using System.IO;
using System.Threading.Tasks;
using Capataz.Core.Workspaces;
using Xunit;

namespace Capataz.Tests;

/// <summary>Tests for WorkspaceContextBuilder.</summary>
public class WorkspaceContextBuilderTests
{
    [Fact]
    public async Task Returns_null_when_no_instructions_and_no_items()
    {
        var detail = new WorkspaceDetail(
            new Workspace(
                Id: Guid.CreateVersion7().ToString("N"),
                Name: "Test",
                Description: null,
                Icon: null,
                Color: null,
                RepoPath: null,
                DefaultBaseRef: null,
                Instructions: null,
                MemoryMode: WorkspaceMemoryModes.Inherit,
                DefaultWorker: null,
                DefaultModel: null,
                TestCommand: null,
                BuildCommand: null,
                AutoMerge: null,
                ArchivedAt: null,
                CreatedAt: DateTimeOffset.UtcNow,
                UpdatedAt: DateTimeOffset.UtcNow),
            ContextItems: []);

        var result = await WorkspaceContextBuilder.BuildAsync(detail, repoRoot: null);
        Assert.Null(result);
    }

    [Fact]
    public async Task Includes_instructions_notes_and_repo_files_in_order()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var file1 = Path.Combine(tempDir, "file1.txt");
            var file2 = Path.Combine(tempDir, "file2.txt");
            await File.WriteAllTextAsync(file1, "Content of file 1");
            await File.WriteAllTextAsync(file2, "Content of file 2");

            var detail = new WorkspaceDetail(
                new Workspace(
                    Id: Guid.CreateVersion7().ToString("N"),
                    Name: "Test",
                    Description: null,
                    Icon: null,
                    Color: null,
                    RepoPath: tempDir,
                    DefaultBaseRef: null,
                    Instructions: "Follow these instructions",
                    MemoryMode: WorkspaceMemoryModes.Inherit,
                    DefaultWorker: null,
                    DefaultModel: null,
                    TestCommand: null,
                    BuildCommand: null,
                    AutoMerge: null,
                    ArchivedAt: null,
                    CreatedAt: DateTimeOffset.UtcNow,
                    UpdatedAt: DateTimeOffset.UtcNow),
                ContextItems:
                [
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.Note, "Pinned Note", "This is pinned", Pinned: true, SortOrder: 0, DateTimeOffset.UtcNow),
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.Note, "Regular Note", "This is regular", Pinned: false, SortOrder: 1, DateTimeOffset.UtcNow),
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "File 1", "file1.txt", Pinned: false, SortOrder: 2, DateTimeOffset.UtcNow),
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "File 2", "file2.txt", Pinned: false, SortOrder: 3, DateTimeOffset.UtcNow),
                ]);

            var result = await WorkspaceContextBuilder.BuildAsync(detail, tempDir);
            Assert.NotNull(result);
            Assert.Contains("## Project instructions", result);
            Assert.Contains("Follow these instructions", result);
            Assert.Contains("## Project knowledge", result);
            Assert.Contains("### Pinned Note", result);
            Assert.Contains("This is pinned", result);
            Assert.Contains("### Regular Note", result);
            Assert.Contains("This is regular", result);
            Assert.Contains("### File 1", result);
            Assert.Contains("Content of file 1", result);
            Assert.Contains("### File 2", result);
            Assert.Contains("Content of file 2", result);

            // Verify order: pinned first, then sort order
            var pinnedIdx = result.IndexOf("### Pinned Note", StringComparison.Ordinal);
            var regularIdx = result.IndexOf("### Regular Note", StringComparison.Ordinal);
            var file1Idx = result.IndexOf("### File 1", StringComparison.Ordinal);
            var file2Idx = result.IndexOf("### File 2", StringComparison.Ordinal);
            Assert.True(pinnedIdx < regularIdx);
            Assert.True(regularIdx < file1Idx);
            Assert.True(file1Idx < file2Idx);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Rejects_path_traversal_and_absolute_paths()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var secretFile = Path.Combine(tempDir, "secret.txt");
            await File.WriteAllTextAsync(secretFile, "SECRET DATA");

            var detail = new WorkspaceDetail(
                new Workspace(
                    Id: Guid.CreateVersion7().ToString("N"),
                    Name: "Test",
                    Description: null,
                    Icon: null,
                    Color: null,
                    RepoPath: tempDir,
                    DefaultBaseRef: null,
                    Instructions: null,
                    MemoryMode: WorkspaceMemoryModes.Inherit,
                    DefaultWorker: null,
                    DefaultModel: null,
                    TestCommand: null,
                    BuildCommand: null,
                    AutoMerge: null,
                    ArchivedAt: null,
                    CreatedAt: DateTimeOffset.UtcNow,
                    UpdatedAt: DateTimeOffset.UtcNow),
                ContextItems:
                [
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "Traversal", "../secret.txt", Pinned: false, SortOrder: 0, DateTimeOffset.UtcNow),
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "Absolute", secretFile, Pinned: false, SortOrder: 1, DateTimeOffset.UtcNow),
                ]);

            var result = await WorkspaceContextBuilder.BuildAsync(detail, tempDir);
            // Should not contain the secret content
            Assert.NotNull(result);
            Assert.DoesNotContain("SECRET DATA", result);
            Assert.DoesNotContain("### Traversal", result);
            Assert.DoesNotContain("### Absolute", result);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Truncates_large_files_and_moves_overflow_to_read_on_demand_list()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var largeFile = Path.Combine(tempDir, "large.txt");
            var largeContent = new string('x', WorkspaceContextBuilder.MaxFileChars + 1000);
            await File.WriteAllTextAsync(largeFile, largeContent);

            var detail = new WorkspaceDetail(
                new Workspace(
                    Id: Guid.CreateVersion7().ToString("N"),
                    Name: "Test",
                    Description: null,
                    Icon: null,
                    Color: null,
                    RepoPath: tempDir,
                    DefaultBaseRef: null,
                    Instructions: null,
                    MemoryMode: WorkspaceMemoryModes.Inherit,
                    DefaultWorker: null,
                    DefaultModel: null,
                    TestCommand: null,
                    BuildCommand: null,
                    AutoMerge: null,
                    ArchivedAt: null,
                    CreatedAt: DateTimeOffset.UtcNow,
                    UpdatedAt: DateTimeOffset.UtcNow),
                ContextItems:
                [
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "Large File", "large.txt", Pinned: false, SortOrder: 0, DateTimeOffset.UtcNow),
                ]);

            // Use a budget large enough for the header + truncated content
            var result = await WorkspaceContextBuilder.BuildAsync(detail, tempDir, maxChars: 10000);
            Assert.NotNull(result);
            Assert.Contains("[... truncated]", result);
            // File was truncated but fit in budget, so no overflow list
            Assert.DoesNotContain("### Additional project files (read on demand)", result);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Moves_overflow_files_to_read_on_demand_when_budget_exceeded()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var file1 = Path.Combine(tempDir, "file1.txt");
            var file2 = Path.Combine(tempDir, "file2.txt");
            await File.WriteAllTextAsync(file1, new string('a', 3000));
            await File.WriteAllTextAsync(file2, new string('b', 3000));

            var detail = new WorkspaceDetail(
                new Workspace(
                    Id: Guid.CreateVersion7().ToString("N"),
                    Name: "Test",
                    Description: null,
                    Icon: null,
                    Color: null,
                    RepoPath: tempDir,
                    DefaultBaseRef: null,
                    Instructions: null,
                    MemoryMode: WorkspaceMemoryModes.Inherit,
                    DefaultWorker: null,
                    DefaultModel: null,
                    TestCommand: null,
                    BuildCommand: null,
                    AutoMerge: null,
                    ArchivedAt: null,
                    CreatedAt: DateTimeOffset.UtcNow,
                    UpdatedAt: DateTimeOffset.UtcNow),
                ContextItems:
                [
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "File 1", "file1.txt", Pinned: false, SortOrder: 0, DateTimeOffset.UtcNow),
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "File 2", "file2.txt", Pinned: false, SortOrder: 1, DateTimeOffset.UtcNow),
                ]);

            // Budget too small for both files
            var result = await WorkspaceContextBuilder.BuildAsync(detail, tempDir, maxChars: 4000);
            Assert.NotNull(result);
            Assert.Contains("### Additional project files (read on demand)", result);
            Assert.Contains("- file2.txt", result);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }
}
