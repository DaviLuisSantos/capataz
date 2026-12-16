using Capataz.Core;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace Capataz.Tests;

public class JobVerifierTests : IAsyncLifetime
{
    private TempDir _data = null!;
    private TempGitRepo _repo = null!;
    private DataPaths _paths = null!;
    private WorktreeManager _wt = null!;
    private IEventStore _store = null!;

    public async Task InitializeAsync()
    {
        _repo = await TempGitRepo.CreateAsync();
        _data = new TempDir("capataz-jobverifier");
        _paths = new DataPaths(_data.Path);
        var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={_paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.MigrateAsync();
        _store = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        _wt = new WorktreeManager(_repo.Git);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _repo.Dispose();
        _data.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public void IsWebOnlyChange_returns_true_when_all_files_are_in_Capataz_Web()
    {
        var changedFiles = new[]
        {
            "src/Capataz.Web/src/components/App.tsx",
            "src/Capataz.Web/package.json",
            "src/Capataz.Web/vite.config.ts"
        };

        var result = JobVerifier.IsWebOnlyChange(changedFiles);

        Assert.True(result);
    }

    [Fact]
    public void IsWebOnlyChange_returns_false_when_mixed_with_Capataz_Core()
    {
        var changedFiles = new[]
        {
            "src/Capataz.Web/src/components/App.tsx",
            "src/Capataz.Core/Jobs/JobVerifier.cs"
        };

        var result = JobVerifier.IsWebOnlyChange(changedFiles);

        Assert.False(result);
    }

    [Fact]
    public void IsWebOnlyChange_returns_false_when_empty_diff()
    {
        var changedFiles = Array.Empty<string>();

        var result = JobVerifier.IsWebOnlyChange(changedFiles);

        Assert.False(result);
    }

    [Fact]
    public void IsWebOnlyChange_returns_false_when_null_diff()
    {
        var result = JobVerifier.IsWebOnlyChange(null!);

        Assert.False(result);
    }

    [Fact]
    public void IsWebOnlyChange_normalizes_backslashes()
    {
        var changedFiles = new[]
        {
            @"src\Capataz.Web\src\components\App.tsx",
            @"src\Capataz.Web\package.json"
        };

        var result = JobVerifier.IsWebOnlyChange(changedFiles);

        Assert.True(result);
    }

    [Fact]
    public void IsWebOnlyChange_returns_false_when_file_outside_Capataz_Web()
    {
        var changedFiles = new[]
        {
            "src/Capataz.Web/src/components/App.tsx",
            "README.md"
        };

        var result = JobVerifier.IsWebOnlyChange(changedFiles);

        Assert.False(result);
    }

    [Fact]
    public void IsWebOnlyChange_returns_false_for_root_level_file()
    {
        var changedFiles = new[]
        {
            "src/Capataz.Web/src/components/App.tsx",
            "global.json"
        };

        var result = JobVerifier.IsWebOnlyChange(changedFiles);

        Assert.False(result);
    }

    [Fact]
    public async Task VerifyAsync_replaces_dotnet_test_with_npm_build_when_web_only()
    {
        // Create the web project structure with package.json
        var webDir = Path.Combine(_repo.Path, "src", "Capataz.Web");
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "package.json"), """
            {
              "name": "capataz-web",
              "scripts": {
                "build": "echo 'build succeeded'"
              }
            }
            """);

        // Commit the web project
        await _repo.Git.RunAsync(_repo.Path, ["add", "."], CancellationToken.None);
        await _repo.Git.RunAsync(_repo.Path, ["commit", "-m", "Add web project"], CancellationToken.None);
        var baseCommit = (await _repo.Git.RunAsync(_repo.Path, ["rev-parse", "HEAD"], CancellationToken.None)).StdOut.Trim();

        // Modify a web file
        File.WriteAllText(Path.Combine(webDir, "test.txt"), "changed");
        await _repo.Git.RunAsync(_repo.Path, ["add", "."], CancellationToken.None);
        await _repo.Git.RunAsync(_repo.Path, ["commit", "-m", "Change web file"], CancellationToken.None);
        var commit = (await _repo.Git.RunAsync(_repo.Path, ["rev-parse", "HEAD"], CancellationToken.None)).StdOut.Trim();

        var verifier = new JobVerifier(
            new Verifier(new WorktreeManager(_repo.Git)),
            new WorktreeManager(_repo.Git),
            _store,
            Options.Create(new CapatazOptions()),
            _paths);

        var result = await verifier.VerifyAsync(
            "test-job-id", _repo.Path, commit, "dotnet test", CancellationToken.None,
            baseCommit: baseCommit);

        // The command should have been replaced with npm build
        Assert.True(result.Passed, $"Command failed: {string.Join('\n', result.OutputTail)}");
    }

    [Fact]
    public void IsDocsOnlyChange_matches_only_non_empty_documentation_diffs()
    {
        Assert.True(JobVerifier.IsDocsOnlyChange(["README.md", "docs/notes.txt", @"docs\guide.MD", "spec.rst", "arch.adoc"]));
        Assert.False(JobVerifier.IsDocsOnlyChange(["README.md", "src/App.cs"]));
        Assert.False(JobVerifier.IsDocsOnlyChange([]));
        Assert.False(JobVerifier.IsDocsOnlyChange(null!));
    }

    [Fact]
    public async Task VerifyAsync_skips_dotnet_test_when_docs_only()
    {
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, "README.md"), "base");
        await _repo.Git.RunAsync(_repo.Path, ["add", "."], CancellationToken.None);
        await _repo.Git.RunAsync(_repo.Path, ["commit", "-m", "Base readme"], CancellationToken.None);
        var baseCommit = (await _repo.Git.RunAsync(_repo.Path, ["rev-parse", "HEAD"], CancellationToken.None)).StdOut.Trim();

        await File.WriteAllTextAsync(Path.Combine(_repo.Path, "README.md"), "updated docs");
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, "NOTES.txt"), "extra");
        await _repo.Git.RunAsync(_repo.Path, ["add", "."], CancellationToken.None);
        await _repo.Git.RunAsync(_repo.Path, ["commit", "-m", "Update docs"], CancellationToken.None);
        var commit = (await _repo.Git.RunAsync(_repo.Path, ["rev-parse", "HEAD"], CancellationToken.None)).StdOut.Trim();

        var verifier = new JobVerifier(
            new Verifier(new WorktreeManager(_repo.Git)),
            new WorktreeManager(_repo.Git),
            _store,
            Options.Create(new CapatazOptions()),
            _paths);

        // No .sln/.csproj exists in TempGitRepo, so running `dotnet test` would fail; skipping passes immediately.
        var result = await verifier.VerifyAsync(
            "docs-job-id", _repo.Path, commit, "dotnet test", CancellationToken.None,
            baseCommit: baseCommit);

        Assert.True(result.Passed);
        Assert.Contains("docs-only", string.Join('\n', result.OutputTail));
    }

    [Fact]
    public async Task VerifyAsync_runs_dotnet_test_when_code_was_renamed_to_a_document()
    {
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, "Foo.cs"), "public class Foo\n{\n    public int A;\n    public int B;\n}\n");
        await _repo.Git.RunCheckedAsync(_repo.Path, ["add", "."], CancellationToken.None);
        await _repo.Git.RunCheckedAsync(_repo.Path, ["commit", "-m", "Add Foo"], CancellationToken.None);
        var baseCommit = (await _repo.Git.RunCheckedAsync(_repo.Path, ["rev-parse", "HEAD"], CancellationToken.None)).Trim();
        await _repo.Git.RunCheckedAsync(_repo.Path, ["mv", "Foo.cs", "Foo.md"], CancellationToken.None);
        await _repo.Git.RunCheckedAsync(_repo.Path, ["commit", "-m", "Rename"], CancellationToken.None);
        var commit = (await _repo.Git.RunCheckedAsync(_repo.Path, ["rev-parse", "HEAD"], CancellationToken.None)).Trim();
        var worktrees = new WorktreeManager(_repo.Git);
        var verifier = new JobVerifier(new Verifier(worktrees), worktrees, _store, Options.Create(new CapatazOptions()), _paths);

        // Without a project `dotnet test` fails, so passing would mean it was skipped.
        var result = await verifier.VerifyAsync(
            "rename-job-id", _repo.Path, commit, "dotnet test", CancellationToken.None, baseCommit: baseCommit);

        Assert.False(result.Passed);
    }
}
