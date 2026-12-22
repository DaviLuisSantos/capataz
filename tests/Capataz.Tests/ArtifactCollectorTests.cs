using Capataz.Core;
using Capataz.Core.Artifacts;
using Capataz.Core.Git;
using Capataz.Core.Kinds;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class ArtifactCollectorTests : IDisposable
{
    private readonly TempDir _dir = new("capataz-collect");

    public void Dispose() => _dir.Dispose();

    private string Root => Path.Combine(_dir.Path, "work");

    private async Task<ArtifactCollector> NewCollectorAsync()
    {
        var paths = new DataPaths(Path.Combine(_dir.Path, "data"));
        var options = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(options);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
        var events = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        return new ArtifactCollector(new ArtifactStore(paths, events, Options.Create(new CapatazOptions())));
    }

    private static void WriteFile(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, name);
    }

    [Fact]
    public async Task Only_files_matching_a_declared_glob_are_collected()
    {
        var collector = await NewCollectorAsync();
        WriteFile(Root, "out/video.mp4");
        WriteFile(Root, "out/frames/first.png");
        WriteFile(Root, "out/notes.txt");
        WriteFile(Root, "video.mp4");

        var stored = await collector.CollectAsync("job", Root,
            [new OutputSpec("out/*.mp4", ArtifactRoles.Final), new OutputSpec("out/**/*.png", ArtifactRoles.Preview)],
            "s1", "render", CancellationToken.None);

        Assert.Equal(["out/video.mp4", "out/frames/first.png"], stored.Select(a => a.Name));
        Assert.Equal([ArtifactRoles.Final, ArtifactRoles.Preview], stored.Select(a => a.Role));
    }

    [Fact]
    public async Task A_path_that_resolves_outside_the_root_is_not_collected()
    {
        var collector = await NewCollectorAsync();
        WriteFile(Root, "inside.txt");
        WriteFile(_dir.Path, "outside.txt");

        var stored = await collector.CollectAsync("job", Root,
            [new OutputSpec("../*.txt", ArtifactRoles.Final), new OutputSpec("*.txt", ArtifactRoles.Final)],
            null, null, CancellationToken.None);

        Assert.Equal(["inside.txt"], stored.Select(a => a.Name));
    }

    [Fact]
    public async Task The_collector_passes_the_meta_of_each_file()
    {
        var collector = await NewCollectorAsync();
        WriteFile(Root, "out/a.png");
        WriteFile(Root, "out/b.png");

        var stored = await collector.CollectAsync("job", Root, [new OutputSpec("out/*.png", ArtifactRoles.Preview)],
            null, null, CancellationToken.None,
            name => name == "out/a.png" ? new Dictionary<string, string> { ["scene"] = name } : null);

        Assert.Equal("out/a.png", stored[0].Meta!["scene"]);
        Assert.Null(stored[1].Meta);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task After_run_is_called_before_the_slot_is_reset()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var verifier = new Verifier(new WorktreeManager(repo.Git, Build.Reaper()))
        {
            WarmPool = true,
            PoolRoot = Path.Combine(_dir.Path, "pool"),
            MaxConcurrentRuns = 1,
        };
        var seen = false;
        var output = new List<string>();

        var result = await verifier.VerifyAsync(
            repo.Path, repo.InitialCommit, Path.Combine(_dir.Path, "verify", "run"), "echo made> made.txt",
            TimeSpan.FromSeconds(60),
            line =>
            {
                lock (output)
                    output.Add(line.Text);
                return ValueTask.CompletedTask;
            },
            CancellationToken.None,
            afterRun: (workdir, _) =>
            {
                seen = File.Exists(Path.Combine(workdir, "made.txt"));
                throw new InvalidOperationException("collect broke");
            });

        Assert.True(seen);
        Assert.True(result.Passed, string.Join('\n', result.OutputTail));
        Assert.Contains(output, l => l.Contains("collect broke", StringComparison.Ordinal));
    }
}
