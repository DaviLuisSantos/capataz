using Capataz.Core;
using Capataz.Core.Artifacts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Capataz.Tests;

[Trait("Category", "Slow")]
public class ArtifactExporterTests
{
    private sealed record Setup(ArtifactExporter Exporter, ArtifactStore Artifacts, SqliteEventStore Events, string Folder);

    private static async Task<Setup> CreateAsync(TempDir dir)
    {
        var paths = new DataPaths(Path.Combine(dir.Path, "data"));
        var db = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(db);
        await using (var context = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(context);
        var events = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        var artifacts = new ArtifactStore(paths, events, Microsoft.Extensions.Options.Options.Create(new CapatazOptions()));
        var folder = Directory.CreateDirectory(Path.Combine(dir.Path, "folder")).FullName;
        return new Setup(new ArtifactExporter(artifacts, events, new GitClient()), artifacts, events, folder);
    }

    private static async Task StoreAsync(Setup setup, TempDir dir, string name, string content)
    {
        var source = Path.Combine(dir.Path, "source.bin");
        await File.WriteAllTextAsync(source, content);
        await setup.Artifacts.StoreAsync("job", source, name, ArtifactRoles.Final, null, null, null, CancellationToken.None);
    }

    private static Task<ArtifactsExported?> ExportAsync(Setup setup) =>
        setup.Exporter.ExportAsync("job", setup.Folder, CancellationToken.None);

    private static string Read(Setup setup, string name) => File.ReadAllText(Path.Combine(setup.Folder, name));

    [Fact]
    public async Task The_final_video_lands_in_the_folder()
    {
        using var dir = new TempDir();
        var setup = await CreateAsync(dir);
        await StoreAsync(setup, dir, "out/final.mp4", "video");

        var exported = (await ExportAsync(setup))!;

        Assert.Equal(["out/final.mp4"], exported.Files);
        Assert.Equal("video", Read(setup, "out/final.mp4"));
        Assert.Single(await setup.Events.ReadJobAsync("job"), e => e.Type == JobEventTypes.ArtifactsExported);
    }

    [Fact]
    public async Task An_existing_different_file_is_kept_under_another_name()
    {
        using var dir = new TempDir();
        var setup = await CreateAsync(dir);
        await File.WriteAllTextAsync(Path.Combine(setup.Folder, "final.mp4"), "old");
        await StoreAsync(setup, dir, "final.mp4", "new");

        var exported = (await ExportAsync(setup))!;

        Assert.Equal(["final.anterior.mp4"], exported.Kept);
        Assert.Equal("old", Read(setup, "final.anterior.mp4"));
        Assert.Equal("new", Read(setup, "final.mp4"));
    }

    [Fact]
    public async Task Exporting_twice_changes_nothing_the_second_time()
    {
        using var dir = new TempDir();
        var setup = await CreateAsync(dir);
        await StoreAsync(setup, dir, "final.mp4", "video");
        await ExportAsync(setup);

        var second = (await ExportAsync(setup))!;

        Assert.Empty(second.Files);
        Assert.Empty(second.Kept);
        Assert.Empty(second.Skipped);
        Assert.Single(Directory.GetFiles(setup.Folder));
    }

    [Fact]
    public async Task Only_the_latest_version_of_a_final_is_exported()
    {
        using var dir = new TempDir();
        var setup = await CreateAsync(dir);
        await StoreAsync(setup, dir, "final.mp4", "first");
        await StoreAsync(setup, dir, "final.mp4", "second");

        var exported = (await ExportAsync(setup))!;

        Assert.Equal(["final.mp4"], exported.Files);
        Assert.Empty(exported.Kept);
        Assert.Equal("second", Read(setup, "final.mp4"));
    }

    [Fact]
    public async Task A_name_that_leaves_the_folder_is_skipped()
    {
        using var dir = new TempDir();
        var setup = await CreateAsync(dir);
        await StoreAsync(setup, dir, "../escaped.mp4", "video");

        var exported = (await ExportAsync(setup))!;

        Assert.Equal(["../escaped.mp4"], exported.Skipped);
        Assert.Empty(exported.Files);
        Assert.False(File.Exists(Path.Combine(dir.Path, "escaped.mp4")));
    }
}
