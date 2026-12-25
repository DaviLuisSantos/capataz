using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>What is tried before a model repairs: the repository's fix command, and failure output cut down to the failures.</summary>
public sealed class DeterministicFixTests : IAsyncLifetime
{
    private static readonly string VerifyCommand = OperatingSystem.IsWindows()
        ? "findstr /c:FIXED build.txt"
        : "grep -q FIXED build.txt";

    private const string Branch = "capataz/job-test/s1";

    private readonly TempDir _data = new("capataz-fix");
    private TempGitRepo _repo = null!;
    private WorktreeManager _worktrees = null!;
    private SqliteEventStore _store = null!;
    private DataPaths _paths = null!;
    private readonly TaskEventHub _hub = new();
    private string _broken = null!;

    public async Task InitializeAsync()
    {
        _repo = await TempGitRepo.CreateAsync();
        _worktrees = new WorktreeManager(_repo.Git, Build.Reaper());
        _paths = new DataPaths(_data.Path);
        var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={_paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
        _store = new SqliteEventStore(factory, _hub, TimeProvider.System);

        var path = Path.Combine(_data.Path, "seed");
        await _worktrees.CreateBranchWorktreeAsync(_repo.Path, path, Branch, _repo.InitialCommit);
        await File.WriteAllTextAsync(Path.Combine(path, "build.txt"), "broken\n");
        _broken = (await _worktrees.CommitAllAsync(path, "subtask work"))!.Commit;
        await _worktrees.RemoveWorktreeAsync(_repo.Path, path);
    }

    public Task DisposeAsync()
    {
        _repo.Dispose();
        _data.Dispose();
        return Task.CompletedTask;
    }

    private void FixCommand(string command) =>
        File.WriteAllText(Path.Combine(_repo.Path, RepoConfig.FileName), $$"""{ "fixCommand": "{{command}}" }""");

    private RepairEngine Engine(bool workerFixes, Action<RepairOptions>? configure = null)
    {
        var capataz = new CapatazOptions();
        configure?.Invoke(capataz.Repair);
        var content = workerFixes ? "FIXED\n" : "still broken\n";
        return Build.RepairEngine(
            new WorkerRegistry([new FakeWorker(new FakeWorkerOptions { Name = "cheap", FileName = "build.txt", Content = content })]),
            new FakeWorker(new FakeWorkerOptions { Name = "claude", FileName = "build.txt", Content = "still broken\n" }),
            _worktrees, new Verifier(_worktrees), _store, _paths, Options.Create(capataz), hub: _hub);
    }

    private RepairRequest Request(string jobId, RepairKind kind = RepairKind.SubtaskBuild) => new(
        jobId, "s1", kind, _repo.Path, Branch, "Make the build pass", "cheap", VerifyCommand,
        ["build.txt"], ["error: build.txt is broken"], [], null);

    private async Task<List<(string Type, int Rung, string Worker)>> RepairsAsync(string jobId) =>
        (await _store.ReadJobAsync(jobId))
            .Where(e => e.Type is JobEventTypes.RepairStarted or JobEventTypes.RepairFinished)
            .Select(e => e.Type == JobEventTypes.RepairStarted
                ? (e.Type, e.GetPayload<RepairStarted>().Rung, e.GetPayload<RepairStarted>().Worker)
                : (e.Type, e.GetPayload<RepairFinished>().Rung, e.GetPayload<RepairFinished>().Worker))
            .ToList();

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_fix_command_repairs_without_a_model()
    {
        FixCommand("echo FIXED> build.txt");

        var outcome = await Engine(workerFixes: false).RepairAsync(Request("job1"), null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Equal(0, outcome.RungUsed);
        Assert.Equal(0, outcome.ClaudeCalls);
        Assert.Equal(0m, outcome.CostUsd);
        Assert.Equal(outcome.Commit, await _worktrees.ResolveCommitAsync(_repo.Path, Branch));
        Assert.Equal(
            [(JobEventTypes.RepairStarted, 0, FixCommands.WorkerName), (JobEventTypes.RepairFinished, 0, FixCommands.WorkerName)],
            await RepairsAsync("job1"));
        var finished = (await _store.ReadJobAsync("job1")).Last().GetPayload<RepairFinished>();
        Assert.True(finished.Succeeded);
        Assert.Null(finished.CostUsd);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_fix_that_does_not_pass_is_taken_off_the_branch_and_the_ladder_goes_on()
    {
        FixCommand("echo nope> build.txt");

        var outcome = await Engine(workerFixes: true).RepairAsync(Request("job2"), null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Equal(1, outcome.RungUsed);
        var repairs = await RepairsAsync("job2");
        Assert.Equal([0, 0, 1, 1], repairs.Select(r => r.Rung));
        var fix = (await _store.ReadJobAsync("job2")).First(e => e.Type == JobEventTypes.RepairFinished).GetPayload<RepairFinished>();
        Assert.False(fix.Succeeded);
        Assert.StartsWith("verification failed", fix.Reason);
        // The worker's commit sits right on the original work: the fix command's commit is gone.
        Assert.Equal(_broken, await _worktrees.ResolveCommitAsync(_repo.Path, outcome.Commit + "~1"));
    }

    [Fact]
    public void The_command_is_the_repository_s_own_or_dotnet_format_over_the_changed_files()
    {
        using var dir = new TempDir("capataz-fixcmd");
        var options = new RepairOptions();
        string[] changed = ["src/A.cs", "README.md", "src\\B.cs"];

        Assert.Null(FixCommands.Resolve(dir.Path, null, options, changed, out _)); // no solution, no project
        File.WriteAllText(Path.Combine(dir.Path, "App.sln"), "");
        Assert.Equal("dotnet format \"App.sln\" --include \"src/A.cs\" \"src/B.cs\"", FixCommands.Resolve(dir.Path, null, options, changed, out _));
        Assert.Null(FixCommands.Resolve(dir.Path, null, options, ["README.md"], out _));
        Assert.Null(FixCommands.Resolve(dir.Path, null, new RepairOptions { AutoDetectFix = false }, changed, out _));
        Assert.Equal("npm run lint:fix",
            FixCommands.Resolve(dir.Path, new RepoConfig(null, null, null, FixCommand: " npm run lint:fix "), options, changed, out _));
        File.WriteAllText(Path.Combine(dir.Path, "Other.sln"), "");
        Assert.Null(FixCommands.Resolve(dir.Path, null, options, changed, out _)); // two solutions: which one is a guess
    }

    [Theory]
    [InlineData("Foo.cs(12,5): error CS0246: The type or namespace name 'Bar' could not be found", false)]
    [InlineData("Assert.Equal() Failure: Expected 3, Actual 4", false)]
    [InlineData("Foo.cs(3,1): error IDE0005: Using directive is unnecessary", true)]
    [InlineData("Foo.cs(9,1): error SA1028: Code should not contain trailing whitespace", true)]
    [InlineData("Foo.cs(4,9): warning CA1822: Member 'Bar' does not access instance data", false)]
    [InlineData("Foo.cs(3,1): error IDE0005: Using directive is unnecessary\nFoo.cs(12,5): error CS0246: 'Bar' could not be found", false)]
    public void Format_runs_only_for_style_diagnostics(string output, bool expected) =>
        Assert.Equal(expected, FixCommands.LogAsksForFormat(output.Split('\n')));

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_autodetected_format_is_not_tried_on_a_compile_error()
    {
        File.WriteAllText(Path.Combine(_repo.Path, "App.sln"), "");
        var request = Request("job3") with
        {
            ChangedFiles = ["A.cs"],
            FailureOutputTail = ["A.cs(1,1): error CS0246: The type or namespace name 'Bar' could not be found"],
        };

        var outcome = await Engine(workerFixes: true, o => o.AutoDetectFix = true).RepairAsync(request, null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.DoesNotContain(await RepairsAsync("job3"), r => r.Rung == 0);
    }

    [Theory]
    [InlineData(@"src\A.cs(12,5): error CS1002: ; expected [D:\x\A.csproj]", true)]
    [InlineData("src/a.ts(3,1): error TS2304: Cannot find name 'x'.", true)]
    [InlineData("  Failed Capataz.Tests.FooTests.Bar [12 ms]", true)]
    [InlineData("  Assert.Equal() Failure: Values differ", true)]
    [InlineData("           Expected: 1", true)]
    [InlineData("System.InvalidOperationException: boom", true)]
    [InlineData("E   AssertionError: assert 1 == 2", true)]
    [InlineData("--- FAIL: TestFoo (0.00s)", true)]
    [InlineData("    0 Error(s)", false)]
    [InlineData("  Passed Capataz.Tests.FooTests.Baz [1 ms]", false)]
    [InlineData("warning CS0168: The variable 'e' is declared but never used", false)]
    [InlineData("Restored D:\\x\\A.csproj (in 320 ms).", false)]
    public void Failure_lines_are_told_from_the_rest(string line, bool failure) =>
        Assert.Equal(failure, FailureDigest.IsFailure(line));

    [Fact]
    public void The_digest_puts_early_failures_before_the_tail_once()
    {
        string[] tail = ["line 59", "error CS1002: ; expected", "line 60"];

        var composed = FailureDigest.Compose(["error CS0103: no x", "  error CS1002: ; expected ", "error CS0103: no y"], tail, 2);

        Assert.Equal(
            [FailureDigest.Header, "error CS0103: no x", "error CS0103: no y", FailureDigest.Footer, .. tail], composed);
        Assert.Same(tail, FailureDigest.Compose([], tail, 5));
        Assert.Same(tail, FailureDigest.Compose(["error CS1002: ; expected"], tail, 5));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_failed_verification_keeps_the_error_that_scrolled_out_of_the_tail()
    {
        var command = OperatingSystem.IsWindows()
            ? "(echo A.cs: error CS1002: semicolon expected& for /L %i in (1,1,80) do @echo line %i) & exit /b 1"
            : "echo 'A.cs: error CS1002: semicolon expected'; for i in $(seq 1 80); do echo line $i; done; exit 1";
        var verifier = new Verifier(_worktrees);

        var result = await verifier.VerifyAsync(
            _repo.Path, _broken, Path.Combine(_data.Path, "verify-digest"), command, TimeSpan.FromSeconds(60),
            _ => ValueTask.CompletedTask, CancellationToken.None);

        Assert.False(result.Passed);
        Assert.Equal(FailureDigest.Header, result.OutputTail[0]);
        Assert.Contains("error CS1002", result.OutputTail[1]);
        Assert.Equal("line 80", result.OutputTail[^1].Trim());
        Assert.True(result.OutputTail.Count <= 60);
    }
}
