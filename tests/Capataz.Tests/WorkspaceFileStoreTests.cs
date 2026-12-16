using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Capataz.Core;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Options;
using Xunit;

namespace Capataz.Tests;

/// <summary>Tests for WorkspaceFileStore and ContextBuilder file support.</summary>
public class WorkspaceFileStoreTests
{
    private static (WorkspaceFileStore store, string tempRoot) CreateStore()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var paths = new DataPaths(tempRoot);
        var options = Options.Create(new CapatazOptions
        {
            Workspaces = new WorkspaceOptions
            {
                MaxUploadedFileBytes = 524288, // 512 KB
                MaxWorkspaceFilesBytes = 5242880 // 5 MB
            }
        });
        var store = new WorkspaceFileStore(paths, options);
        return (store, tempRoot);
    }

    [Fact]
    public async Task Saves_allowed_text_file_and_rejects_binary_or_traversal_names()
    {
        var (store, tempRoot) = CreateStore();
        try
        {
            var workspaceId = "test-ws";

            // Save valid .md file
            var savedName = await store.SaveTextFileAsync(workspaceId, "notes.md", "# My Notes\nContent here");
            Assert.NotNull(savedName);
            Assert.EndsWith("_notes.md", savedName);

            // Verify file exists
            var workspaceDir = Path.Combine(tempRoot, "workspace-files", workspaceId);
            var files = Directory.GetFiles(workspaceDir);
            Assert.Single(files);
            Assert.Equal("# My Notes\nContent here", await File.ReadAllTextAsync(files[0]));

            // Save valid .cs file
            var savedName2 = await store.SaveTextFileAsync(workspaceId, "code.cs", "public class Test { }");
            Assert.NotNull(savedName2);
            Assert.EndsWith("_code.cs", savedName2);

            // Reject binary extension (.exe)
            await Assert.ThrowsAsync<ArgumentException>(async () =>
                await store.SaveTextFileAsync(workspaceId, "malware.exe", "binary content"));

            // Reject path traversal in file name
            await Assert.ThrowsAsync<ArgumentException>(async () =>
                await store.SaveTextFileAsync(workspaceId, "../escape.txt", "bad"));

            // Reject absolute path
            await Assert.ThrowsAsync<ArgumentException>(async () =>
                await store.SaveTextFileAsync(workspaceId, "/absolute/path.txt", "bad"));

            // Reject invalid chars
            await Assert.ThrowsAsync<ArgumentException>(async () =>
                await store.SaveTextFileAsync(workspaceId, "file|name.txt", "bad"));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task Rejects_file_exceeding_max_bytes()
    {
        var (store, tempRoot) = CreateStore();
        try
        {
            var workspaceId = "test-ws";

            // Create content larger than 512 KB
            var largeContent = new string('x', 600_000); // ~600 KB

            await Assert.ThrowsAsync<ArgumentException>(async () =>
                await store.SaveTextFileAsync(workspaceId, "large.txt", largeContent));

            // Valid size should work
            var validContent = new string('x', 100_000); // ~100 KB
            var savedName = await store.SaveTextFileAsync(workspaceId, "valid.txt", validContent);
            Assert.NotNull(savedName);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task DeleteFile_removes_file_and_cleans_empty_directory()
    {
        var (store, tempRoot) = CreateStore();
        try
        {
            var workspaceId = "test-ws";

            var savedName = await store.SaveTextFileAsync(workspaceId, "test.txt", "content");
            var workspaceDir = Path.Combine(tempRoot, "workspace-files", workspaceId);
            Assert.True(Directory.Exists(workspaceDir));
            Assert.Single(Directory.GetFiles(workspaceDir));

            store.DeleteFile(workspaceId, savedName);

            Assert.False(File.Exists(Path.Combine(workspaceDir, savedName)));
            Assert.False(Directory.Exists(workspaceDir)); // Directory should be cleaned up

            // Deleting non-existent file should not throw
            store.DeleteFile(workspaceId, "nonexistent.txt");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task ReadTextFile_returns_content_and_rejects_traversal()
    {
        var (store, tempRoot) = CreateStore();
        try
        {
            var workspaceId = "test-ws";
            var savedName = await store.SaveTextFileAsync(workspaceId, "notes.md", "# Notes\nhello");

            var content = await store.ReadTextFileAsync(workspaceId, savedName);
            Assert.Equal("# Notes\nhello", content);

            // Missing files yield null instead of throwing.
            Assert.Null(await store.ReadTextFileAsync(workspaceId, "does-not-exist.md"));

            // Same anti-traversal validation as DeleteFile.
            await Assert.ThrowsAsync<ArgumentException>(() => store.ReadTextFileAsync(workspaceId, "../escape.txt"));
            await Assert.ThrowsAsync<ArgumentException>(() => store.ReadTextFileAsync(workspaceId, "sub/file.md"));
            await Assert.ThrowsAsync<ArgumentException>(() => store.ReadTextFileAsync(workspaceId, "..\\escape.txt"));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task Rejects_total_workspace_size_exceeding_limit()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var paths = new DataPaths(tempRoot);
        var options = Options.Create(new CapatazOptions
        {
            Workspaces = new WorkspaceOptions
            {
                MaxUploadedFileBytes = 524288,
                MaxWorkspaceFilesBytes = 1000 // 1 KB total limit for test
            }
        });
        var store = new WorkspaceFileStore(paths, options);

        try
        {
            var workspaceId = "test-ws";

            // First file - 600 bytes
            await store.SaveTextFileAsync(workspaceId, "file1.txt", new string('x', 600));

            // Second file - 500 bytes (would exceed 1000 total)
            await Assert.ThrowsAsync<ArgumentException>(async () =>
                await store.SaveTextFileAsync(workspaceId, "file2.txt", new string('y', 500)));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task ContextBuilder_includes_uploaded_file_items_within_budget()
    {
        var (store, tempRoot) = CreateStore();
        try
        {
            var workspaceId = "test-ws";

            // Save a file
            var savedName = await store.SaveTextFileAsync(workspaceId, "guide.md", "# API Guide\n\nUse GET /users to list users.\n\n## Authentication\nBearer token required.");

            // Create workspace detail with file context item
            var detail = new WorkspaceDetail(
                new Workspace(
                    workspaceId, "Test Project", null, null, null, null, null,
                    "Project instructions", "inherit", null, null, null, null, null, null,
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                    "manual", null, null, null, null, null, 0),
                new[]
                {
                    new WorkspaceContextItem(
                        "item-1", workspaceId, WorkspaceContextKinds.File,
                        "API Guide", savedName, false, 0, DateTimeOffset.UtcNow)
                });

            // Build context with filesRoot
            var filesRoot = Path.Combine(tempRoot, "workspace-files", workspaceId);
            var context = await WorkspaceContextBuilder.BuildAsync(detail, repoRoot: null, filesRoot: filesRoot);

            Assert.NotNull(context);
            Assert.Contains("## Project instructions", context);
            Assert.Contains("Project instructions", context);
            Assert.Contains("## Project knowledge", context);
            Assert.Contains("### API Guide", context);
            Assert.Contains("GET /users", context);
            Assert.Contains("Bearer token", context);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task ContextBuilder_respects_max_file_chars_budget()
    {
        var (store, tempRoot) = CreateStore();
        try
        {
            var workspaceId = "test-ws";

            // Save a large file (larger than MaxFileChars = 4000)
            var largeContent = "# Large File\n\n" + new string('x', 5000);
            var savedName = await store.SaveTextFileAsync(workspaceId, "large.md", largeContent);

            var detail = new WorkspaceDetail(
                new Workspace(
                    workspaceId, "Test Project", null, null, null, null, null,
                    "", "inherit", null, null, null, null, null, null,
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                    "manual", null, null, null, null, null, 0),
                new[]
                {
                    new WorkspaceContextItem(
                        "item-1", workspaceId, WorkspaceContextKinds.File,
                        "Large File", savedName, false, 0, DateTimeOffset.UtcNow)
                });

            var filesRoot = Path.Combine(tempRoot, "workspace-files", workspaceId);
            var context = await WorkspaceContextBuilder.BuildAsync(detail, repoRoot: null, maxChars: 8000, filesRoot: filesRoot);

            Assert.NotNull(context);
            Assert.Contains("### Large File", context);
            Assert.Contains("[... truncated]", context); // Should be truncated
            Assert.True(context.Length <= 8000);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task ContextBuilder_overflow_when_budget_exceeded()
    {
        var (store, tempRoot) = CreateStore();
        try
        {
            var workspaceId = "test-ws";

            // Save multiple files with larger content - use returned names
            var name1 = await store.SaveTextFileAsync(workspaceId, "file1.txt", new string('x', 200));
            var name2 = await store.SaveTextFileAsync(workspaceId, "file2.txt", new string('y', 200));
            var name3 = await store.SaveTextFileAsync(workspaceId, "file3.txt", new string('z', 200));

            var detail = new WorkspaceDetail(
                new Workspace(
                    workspaceId, "Test Project", null, null, null, null, null,
                    "", "inherit", null, null, null, null, null, null,
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                    "manual", null, null, null, null, null, 0),
                new[]
                {
                    new WorkspaceContextItem("1", workspaceId, WorkspaceContextKinds.File, "File 1", name1, false, 0, DateTimeOffset.UtcNow),
                    new WorkspaceContextItem("2", workspaceId, WorkspaceContextKinds.File, "File 2", name2, false, 1, DateTimeOffset.UtcNow),
                    new WorkspaceContextItem("3", workspaceId, WorkspaceContextKinds.File, "File 3", name3, false, 2, DateTimeOffset.UtcNow),
                });

            var filesRoot = Path.Combine(tempRoot, "workspace-files", workspaceId);
            var context = await WorkspaceContextBuilder.BuildAsync(detail, repoRoot: null, maxChars: 400, filesRoot: filesRoot);

            Assert.NotNull(context);
            // Should include some files and overflow notice
            Assert.Contains("Additional project files (read on demand)", context);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }
}