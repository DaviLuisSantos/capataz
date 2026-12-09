using Capataz.Core.Git;
using Capataz.Core.Verification;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class VerifierOverlayTests : IDisposable
{
    private static readonly string[] Identity =
        ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false"];

    private readonly TempGitRepo _repo;
    private readonly TempDir _data = new("capataz-overlay");

    public VerifierOverlayTests()
    {
        _repo = TempGitRepo.CreateAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _repo.Dispose();
        _data.Dispose();
    }

    private async Task<string> CommitAsync(string message)
    {
        await _repo.Git.RunCheckedAsync(_repo.Path, ["add", "-A"]);
        await _repo.Git.RunCheckedAsync(_repo.Path, [.. Identity, "commit", "-q", "-m", message]);
        return (await _repo.Git.RunCheckedAsync(_repo.Path, ["rev-parse", "HEAD"])).Trim();
    }

    private async Task WriteAsync(string relative, string content)
    {
        var full = Path.Combine(_repo.Path, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, content);
    }

    // Passes only when tests/foo.txt holds the base content.
    private static string CheckBase => OperatingSystem.IsWindows()
        ? "findstr /c:\"base-content\" tests\\foo.txt"
        : "grep base-content tests/foo.txt";

    private Task<VerificationResult> VerifyAsync(bool warmPool, string commit, TestOverlay? overlay)
    {
        var verifier = new Verifier(new WorktreeManager(_repo.Git))
        {
            WarmPool = warmPool,
            PoolRoot = Path.Combine(_data.Path, "pool"),
            MaxConcurrentRuns = 1,
        };
        return verifier.VerifyAsync(
            _repo.Path, commit, Path.Combine(_data.Path, "verify", "run"), CheckBase, TimeSpan.FromSeconds(60),
            _ => ValueTask.CompletedTask, CancellationToken.None, overlay);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_modified_existing_test_goes_back_to_the_base_version(bool warmPool)
    {
        await WriteAsync("tests/foo.txt", "base-content\n");
        var baseCommit = await CommitAsync("base");
        await WriteAsync("tests/foo.txt", "weakened\n");
        var head = await CommitAsync("worker");

        var without = await VerifyAsync(warmPool, head, overlay: null);
        var with = await VerifyAsync(warmPool, head, new TestOverlay(baseCommit, ["tests/foo.txt"]));

        Assert.False(without.Passed);
        Assert.True(with.Passed, string.Join('\n', with.OutputTail));
    }

    [Fact]
    public async Task A_deleted_existing_test_is_brought_back()
    {
        await WriteAsync("tests/foo.txt", "base-content\n");
        var baseCommit = await CommitAsync("base");
        File.Delete(Path.Combine(_repo.Path, "tests", "foo.txt"));
        var head = await CommitAsync("worker deletes the test");

        var result = await VerifyAsync(warmPool: false, head, new TestOverlay(baseCommit, ["tests/foo.txt"]));

        Assert.True(result.Passed, string.Join('\n', result.OutputTail));
    }

    [Fact]
    public async Task A_path_missing_from_the_base_is_ignored()
    {
        await WriteAsync("tests/foo.txt", "base-content\n");
        var baseCommit = await CommitAsync("base");
        await WriteAsync("tests/new.txt", "added by the worker\n");
        var head = await CommitAsync("worker adds a test");

        var result = await VerifyAsync(warmPool: false, head, new TestOverlay(baseCommit, ["tests/new.txt"]));

        Assert.True(result.Passed, string.Join('\n', result.OutputTail));
    }

    [Fact]
    public void The_report_asks_for_an_overlay_only_when_existing_tests_were_touched()
    {
        var untouched = new TestGuardReport(["tests/new.txt"], [], [], []);
        var touched = new TestGuardReport([], ["tests/a.txt"], ["tests/b.txt"], []);

        Assert.Null(untouched.Overlay("abc"));
        var overlay = touched.Overlay("abc");
        Assert.NotNull(overlay);
        Assert.Equal("abc", overlay.BaseCommit);
        Assert.Equal(new[] { "tests/a.txt", "tests/b.txt" }, overlay.RestorePaths);
    }
}
