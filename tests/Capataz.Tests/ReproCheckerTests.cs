using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class ReproCheckerTests : IAsyncLifetime
{
    private const string JobId = "job-repro1234";

    private TempGitRepo _repo = null!;
    private TempDir _data = null!;
    private string _baseCommit = "";

    // Test commands that depend only on which files the worktree holds.
    private static readonly string FailsWithoutFix = OperatingSystem.IsWindows()
        ? @"if not exist src\fix.txt exit /b 1" : "test -e src/fix.txt";
    private static readonly string PassesWithTestFile = OperatingSystem.IsWindows()
        ? @"if not exist tests\new.test.txt exit /b 1" : "test -e tests/new.test.txt";
    private static readonly string AlwaysFails = OperatingSystem.IsWindows() ? "exit /b 1" : "exit 1";
    private static readonly string SlowCommand = OperatingSystem.IsWindows() ? "ping -n 20 127.0.0.1 >nul" : "sleep 20";

    private static bool IsTestFile(string path) => path.StartsWith("tests/", StringComparison.Ordinal);

    public async Task InitializeAsync()
    {
        _repo = await TempGitRepo.CreateAsync();
        _data = new TempDir("capataz-repro");
        await WriteAsync("tests/old.test.txt", "old\n");
        _baseCommit = await CommitAsync("base");
    }

    public Task DisposeAsync()
    {
        _repo.Dispose();
        _data.Dispose();
        return Task.CompletedTask;
    }

    private async Task WriteAsync(string relative, string content)
    {
        var full = Path.Combine(_repo.Path, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, content);
    }

    private async Task<string> CommitAsync(string message)
    {
        await _repo.Git.RunCheckedAsync(_repo.Path, ["add", "-A"]);
        await _repo.Git.RunCheckedAsync(_repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", message]);
        return (await _repo.Git.RunCheckedAsync(_repo.Path, ["rev-parse", "HEAD"])).Trim();
    }

    /// <summary>The final commit: a new test, a deleted test and a source fix.</summary>
    private async Task<string> CommitFixWithTestsAsync()
    {
        await WriteAsync("tests/new.test.txt", "new\n");
        File.Delete(Path.Combine(_repo.Path, "tests", "old.test.txt"));
        await WriteAsync("src/fix.txt", "fix\n");
        return await CommitAsync("fix with tests");
    }

    private ReproChecker NewChecker(int timeoutSeconds = 120)
    {
        var options = new CapatazOptions();
        options.Repair.JobVerifyTimeoutSeconds = timeoutSeconds;
        var paths = new DataPaths(_data.Path);
        var worktrees = new WorktreeManager(_repo.Git, Build.Reaper());
        var verifier = new JobVerifier(new Verifier(worktrees), worktrees, null!, Options.Create(options), paths);
        return new ReproChecker(worktrees, verifier, paths);
    }

    private Task<ReproChecked> CheckAsync(string finalCommit, string testCommand, string? buildCommand = null,
        ReproChecker? checker = null, CancellationToken ct = default) =>
        (checker ?? NewChecker()).CheckAsync(JobId, _repo.Path, _baseCommit, finalCommit, testCommand, buildCommand, IsTestFile, ct);

    [Fact]
    [Trait("Category", "Slow")]
    public async Task NoTests_when_the_change_touches_no_test_file()
    {
        await WriteAsync("src/fix.txt", "fix\n");
        var final = await CommitAsync("fix only");

        var result = await CheckAsync(final, AlwaysFails);

        Assert.Equal(ReproOutcomes.NoTests, result.Outcome);
        Assert.Empty(result.TestFiles);
        Assert.Null(result.SyntheticCommit);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Reproduced_when_the_tests_fail_on_the_base_without_the_fix()
    {
        var final = await CommitFixWithTestsAsync();

        var result = await CheckAsync(final, FailsWithoutFix);

        Assert.Equal(ReproOutcomes.Reproduced, result.Outcome);
        Assert.NotNull(result.SyntheticCommit);
        Assert.Contains("tests/new.test.txt", result.TestFiles);
        Assert.Contains("tests/old.test.txt", result.TestFiles);

        // Only the test files of the final commit were applied: the new one added, the old one deleted, the fix left out.
        var tree = (await _repo.Git.RunCheckedAsync(_repo.Path, ["ls-tree", "-r", "--name-only", result.SyntheticCommit!]))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Contains("tests/new.test.txt", tree);
        Assert.DoesNotContain("tests/old.test.txt", tree);
        Assert.DoesNotContain("src/fix.txt", tree);
        // The worktree was removed.
        Assert.False(Directory.Exists(new DataPaths(_data.Path).VerifyWorktree("repro-" + JobId[^8..])));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task NotReproduced_when_the_tests_pass_on_the_base()
    {
        var final = await CommitFixWithTestsAsync();

        var result = await CheckAsync(final, PassesWithTestFile);

        Assert.Equal(ReproOutcomes.NotReproduced, result.Outcome);
        Assert.NotNull(result.SyntheticCommit);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task CompileError_when_the_build_command_fails()
    {
        var final = await CommitFixWithTestsAsync();

        var result = await CheckAsync(final, AlwaysFails, buildCommand: AlwaysFails);

        Assert.Equal(ReproOutcomes.CompileError, result.Outcome);
        Assert.NotNull(result.SyntheticCommit);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Error_when_the_tests_time_out()
    {
        var final = await CommitFixWithTestsAsync();

        var result = await CheckAsync(final, SlowCommand, checker: NewChecker(timeoutSeconds: 1));

        Assert.Equal(ReproOutcomes.Error, result.Outcome);
    }

    [Fact]
    public async Task Error_when_git_cannot_resolve_the_commits()
    {
        var result = await CheckAsync(new string('0', 40), AlwaysFails);

        Assert.Equal(ReproOutcomes.Error, result.Outcome);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Cancellation_propagates()
    {
        var final = await CommitFixWithTestsAsync();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CheckAsync(final, AlwaysFails, ct: cts.Token));
    }

    // Only echoes "dotnet test", so the output tail shows the command that ran without starting dotnet.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_repro_runs_only_the_tests_the_fix_brought()
    {
        await WriteAsync("tests/X/FooTests.cs", "// new\n");
        var final = await CommitAsync("fix with tests");
        var command = OperatingSystem.IsWindows() ? "echo dotnet test&& exit /b 1" : "echo dotnet test && exit 1";

        var result = await CheckAsync(final, command);

        Assert.Equal(ReproOutcomes.Reproduced, result.Outcome);
        Assert.Contains(result.OutputTail, l => l.Contains("--filter") && l.Contains("FullyQualifiedName~FooTests"));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_filter_that_runs_no_test_falls_back_to_the_whole_command()
    {
        await WriteAsync("tests/X/FooTests.cs", "// new\n");
        var final = await CommitAsync("fix with tests");

        var result = await CheckAsync(final, "echo dotnet test");

        Assert.Equal(ReproOutcomes.NotReproduced, result.Outcome);
        Assert.Contains(result.OutputTail, l => l.Contains("dotnet test"));
        Assert.DoesNotContain(result.OutputTail, l => l.Contains("--filter"));
    }

    [Theory]
    [InlineData("dotnet test --no-restore", true)]
    [InlineData("cargo test", true)]
    [InlineData("go test ./...", true)]
    [InlineData("mvn -q test", true)]
    [InlineData("./gradlew test", true)]
    [InlineData("npm test", false)]
    [InlineData("pytest", false)]
    public void TestCommandCompiles_recognizes_commands_that_build(string command, bool expected) =>
        Assert.Equal(expected, ReproChecker.TestCommandCompiles(command));
}
