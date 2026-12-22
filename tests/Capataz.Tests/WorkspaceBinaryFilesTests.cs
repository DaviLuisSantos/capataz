using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Capataz.Core;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Options;
using Xunit;

namespace Capataz.Tests;

/// <summary>Tests for binary attachments in WorkspaceFileStore and WorkspaceContextBuilder.</summary>
public class WorkspaceBinaryFilesTests
{
    private static readonly byte[] PngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    private static (WorkspaceFileStore store, string tempRoot) CreateStore()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var paths = new DataPaths(tempRoot);
        var options = Options.Create(new CapatazOptions
        {
            Workspaces = new WorkspaceOptions
            {
                MaxUploadedBinaryBytes = 524288,
                MaxWorkspaceBinaryBytes = 5242880
            }
        });
        var store = new WorkspaceFileStore(paths, options);
        return (store, tempRoot);
    }

    [Fact]
    public async Task A_png_is_stored_and_its_path_is_returned()
    {
        var (store, tempRoot) = CreateStore();
        try
        {
            var workspaceId = "test-ws";
            var storedName = await store.SaveFileAsync(workspaceId, "photo.png", new MemoryStream(PngBytes));

            Assert.EndsWith("_photo.png", storedName);
            Assert.True(WorkspaceFileStore.IsBinaryName(storedName));

            var path = store.BinaryPath(workspaceId, storedName);
            Assert.NotNull(path);
            Assert.True(File.Exists(path));
            Assert.Equal(PngBytes, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task A_file_whose_bytes_do_not_match_its_extension_is_refused_and_leaves_nothing()
    {
        var (store, tempRoot) = CreateStore();
        try
        {
            var workspaceId = "test-ws";

            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.SaveFileAsync(workspaceId, "fake.png", new MemoryStream(Encoding.UTF8.GetBytes("not a png"))));

            // ISO base media box claiming the QuickTime brand, uploaded as an .mp4.
            var quickTime = new byte[]
            {
                0x00, 0x00, 0x00, 0x14,
                (byte)'f', (byte)'t', (byte)'y', (byte)'p',
                (byte)'q', (byte)'t', (byte)' ', (byte)' ',
                0x00, 0x00, 0x00, 0x00
            };
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.SaveFileAsync(workspaceId, "movie.mp4", new MemoryStream(quickTime)));

            var workspaceDir = Path.Combine(tempRoot, "workspace-files", workspaceId);
            if (Directory.Exists(workspaceDir))
                Assert.Empty(Directory.EnumerateFileSystemEntries(workspaceDir));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task A_binary_file_never_enters_the_text_context()
    {
        var (store, tempRoot) = CreateStore();
        try
        {
            var workspaceId = "test-ws";
            var marker = Encoding.UTF8.GetBytes("SECRET_BINARY_MARKER");
            var bytes = PngBytes.Concat(marker).ToArray();
            var storedName = await store.SaveFileAsync(workspaceId, "photo.png", new MemoryStream(bytes));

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
                        "Photo", storedName, false, 0, DateTimeOffset.UtcNow)
                });

            var filesRoot = Path.Combine(tempRoot, "workspace-files", workspaceId);
            var context = await WorkspaceContextBuilder.BuildAsync(detail, repoRoot: null, filesRoot: filesRoot);

            Assert.NotNull(context);
            Assert.Contains("anexo: Photo, image/png, 1 kB", context);
            Assert.DoesNotContain("SECRET_BINARY_MARKER", context);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }
}
