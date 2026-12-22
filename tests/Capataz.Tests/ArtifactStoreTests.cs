using Capataz.Core;
using Capataz.Core.Artifacts;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Capataz.Tests;

public class ArtifactStoreTests
{
    private static async Task<(ArtifactStore Artifacts, SqliteEventStore Events, DataPaths Paths)> CreateAsync(
        TempDir dir, CapatazOptions? options = null)
    {
        var paths = new DataPaths(Path.Combine(dir.Path, "data"));
        var db = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(db);
        await using (var context = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(context);
        var events = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        var artifacts = new ArtifactStore(paths, events, Microsoft.Extensions.Options.Options.Create(options ?? new CapatazOptions()));
        return (artifacts, events, paths);
    }

    private static string Write(TempDir dir, string name, byte[] content)
    {
        var path = Path.Combine(dir.Path, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static Task<ArtifactStored?> StoreAsync(ArtifactStore artifacts, string path, string name) =>
        artifacts.StoreAsync("job", path, name, ArtifactRoles.Final, null, null, null, CancellationToken.None);

    private static string[] Blobs(DataPaths paths) => Directory.Exists(paths.ArtifactsDirectory)
        ? Directory.GetFiles(paths.ArtifactsDirectory, "*", SearchOption.AllDirectories)
        : [];

    [Fact]
    public async Task Two_files_with_the_same_bytes_share_one_blob()
    {
        using var dir = new TempDir();
        var (artifacts, _, paths) = await CreateAsync(dir);
        byte[] content = [1, 2, 3];

        var a = (await StoreAsync(artifacts, Write(dir, "a.bin", content), "a.bin"))!;
        var b = (await StoreAsync(artifacts, Write(dir, "b.bin", content), "b.bin"))!;

        Assert.Equal(a.Sha256, b.Sha256);
        Assert.Single(Blobs(paths));

        // The blob stays while the other artifact still uses it.
        await artifacts.PruneAsync("job", a, "test", CancellationToken.None);
        Assert.NotNull(artifacts.PathOf(b.Sha256));
        await artifacts.PruneAsync("job", b, "test", CancellationToken.None);
        Assert.Null(artifacts.PathOf(b.Sha256));
    }

    [Fact]
    public async Task The_second_store_of_a_name_is_version_2()
    {
        using var dir = new TempDir();
        var (artifacts, events, _) = await CreateAsync(dir);

        var first = await StoreAsync(artifacts, Write(dir, "a.bin", [1]), "out.bin");
        var second = await StoreAsync(artifacts, Write(dir, "a.bin", [2]), "out.bin");

        Assert.Equal(1, first!.Version);
        Assert.Equal(2, second!.Version);
        Assert.Equal(2, (await events.ReadJobAsync("job")).Count(e => e.Type == JobEventTypes.ArtifactStored));
    }

    [Fact]
    public async Task A_file_over_the_limit_is_skipped_and_nothing_is_written()
    {
        using var dir = new TempDir();
        var options = new CapatazOptions();
        options.Artifacts.MaxFileMb = 1;
        var (artifacts, events, paths) = await CreateAsync(dir, options);

        var stored = await StoreAsync(artifacts, Write(dir, "big.bin", new byte[1024 * 1024 + 1]), "big.bin");

        Assert.Null(stored);
        Assert.Empty(await events.ReadJobAsync("job"));
        Assert.Empty(Blobs(paths));
    }

    [Fact]
    public async Task Mime_comes_from_the_bytes_not_from_the_extension()
    {
        using var dir = new TempDir();
        var (artifacts, _, _) = await CreateAsync(dir);

        var png = await StoreAsync(artifacts, Write(dir, "a.txt", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]), "a.txt");
        var fake = await StoreAsync(artifacts, Write(dir, "b.png", "<html>"u8.ToArray()), "b.png");

        Assert.Equal("image/png", png!.Mime);
        Assert.Equal("application/octet-stream", fake!.Mime);
    }
}
