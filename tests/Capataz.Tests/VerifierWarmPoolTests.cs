using Capataz.Core.Git;
using Capataz.Core.Verification;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class VerifierWarmPoolTests : IDisposable
{
    private const string InstallMarker = "installing-deps";

    private static readonly string[] Identity =
        ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false"];

    // The "install" prints a marker (counted below) and creates node_modules, like a real one would;
    // like a real install, it also succeeds when node_modules is already there (a warm slot keeps it).
    private static readonly IReadOnlyList<(string Lockfile, string Command)> Rules =
        [("package-lock.json", OperatingSystem.IsWindows()
            ? $"echo {InstallMarker} && if not exist node_modules mkdir node_modules"
            : $"echo {InstallMarker} && mkdir -p node_modules")];

    // Uses "npm" so that an install is planned, but only prints.
    private const string NodeCommand = "echo npm ok";

    private static readonly string SlowPass = OperatingSystem.IsWindows() ? "ping -n 3 127.0.0.1 >nul" : "sleep 2";

    private readonly TempGitRepo _repo;
    private readonly TempDir _data = new("capataz-pool");

    public VerifierWarmPoolTests()
    {
        _repo = TempGitRepo.CreateAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _repo.Dispose();
        _data.Dispose();
    }

    private string PoolRoot => Path.Combine(_data.Path, "pool");

    private Verifier NewVerifier(int maxConcurrentRuns = 1, bool warmPool = true) =>
        new(new WorktreeManager(_repo.Git))
        {
            WarmPool = warmPool,
            PoolRoot = PoolRoot,
            MaxConcurrentRuns = maxConcurrentRuns,
            InstallRules = Rules,
        };

    private async Task<string> CommitLockfileAsync(string content)
    {
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, "package-lock.json"), content);
        await _repo.Git.RunCheckedAsync(_repo.Path, ["add", "-A"]);
        await _repo.Git.RunCheckedAsync(_repo.Path, [.. Identity, "commit", "-q", "-m", "lockfile " + content.Length]);
        return (await _repo.Git.RunCheckedAsync(_repo.Path, ["rev-parse", "HEAD"])).Trim();
    }

    private async Task<(VerificationResult Result, int Installs)> VerifyAsync(Verifier verifier, string commit, string command = NodeCommand)
    {
        var installs = 0;
        var result = await verifier.VerifyAsync(
            _repo.Path, commit, Path.Combine(_data.Path, "verify", "run"), command, TimeSpan.FromSeconds(60),
            line =>
            {
                if (line.Text.Contains(InstallMarker, StringComparison.Ordinal) && !line.Text.Contains("&&", StringComparison.Ordinal))
                    Interlocked.Increment(ref installs);
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);
        return (result, installs);
    }

    private string[] SlotDirectories()
    {
        var repoDir = Assert.Single(Directory.GetDirectories(PoolRoot));
        return Directory.GetDirectories(repoDir);
    }

    [Fact]
    public async Task Two_runs_in_a_row_reuse_the_slot_and_install_once_while_the_lockfile_is_the_same()
    {
        var commit = await CommitLockfileAsync("{ \"v\": 1 }");
        var verifier = NewVerifier();

        var first = await VerifyAsync(verifier, commit);
        var second = await VerifyAsync(verifier, commit);

        Assert.True(first.Result.Passed, string.Join('\n', first.Result.OutputTail));
        Assert.True(second.Result.Passed, string.Join('\n', second.Result.OutputTail));
        Assert.Equal(1, first.Installs);
        Assert.Equal(0, second.Installs);
        var slot = Assert.Single(SlotDirectories());
        Assert.True(Directory.Exists(Path.Combine(slot, "node_modules")));
        Assert.True(File.Exists(Path.Combine(slot, ".git")));
        // The per-run folder is not used in pool mode.
        Assert.False(Directory.Exists(Path.Combine(_data.Path, "verify", "run")));
    }

    [Fact]
    public async Task A_changed_lockfile_installs_again()
    {
        var before = await CommitLockfileAsync("{ \"v\": 1 }");
        var after = await CommitLockfileAsync("{ \"v\": 2, \"changed\": true }");
        var verifier = NewVerifier();

        var first = await VerifyAsync(verifier, before);
        var same = await VerifyAsync(verifier, before);
        var changed = await VerifyAsync(verifier, after);

        Assert.Equal(1, first.Installs);
        Assert.Equal(0, same.Installs);
        Assert.Equal(1, changed.Installs);
        Assert.True(changed.Result.Passed, string.Join('\n', changed.Result.OutputTail));
        Assert.Single(SlotDirectories());
    }

    [Fact]
    public async Task A_deleted_node_modules_installs_again_even_with_the_same_lockfile()
    {
        var commit = await CommitLockfileAsync("{ \"v\": 1 }");
        var verifier = NewVerifier();
        await VerifyAsync(verifier, commit);
        var slot = Assert.Single(SlotDirectories());
        Directory.Delete(Path.Combine(slot, "node_modules"));

        var again = await VerifyAsync(verifier, commit);

        Assert.Equal(1, again.Installs);
    }

    [Fact]
    public async Task The_slot_is_cleaned_between_runs_but_keeps_the_dependency_folders()
    {
        var commit = await CommitLockfileAsync("{ \"v\": 1 }");
        var verifier = NewVerifier();
        // Leaves an untracked file behind.
        var first = await VerifyAsync(verifier, commit, "echo npm> junk.txt");
        var slot = Assert.Single(SlotDirectories());
        Assert.True(first.Result.Passed, string.Join('\n', first.Result.OutputTail));
        Assert.True(File.Exists(Path.Combine(slot, "junk.txt")));

        var second = await VerifyAsync(verifier, commit);

        Assert.True(second.Result.Passed, string.Join('\n', second.Result.OutputTail));
        Assert.False(File.Exists(Path.Combine(slot, "junk.txt")));
        Assert.True(Directory.Exists(Path.Combine(slot, "node_modules")));
        Assert.True(Directory.Exists(Path.Combine(slot, DependencyInstall.StampFolder)));
        Assert.Equal(0, second.Installs);
    }

    [Fact]
    public async Task A_failed_install_leaves_no_stamp_so_the_next_run_tries_again()
    {
        var commit = await CommitLockfileAsync("{ \"v\": 1 }");
        var verifier = new Verifier(new WorktreeManager(_repo.Git))
        {
            WarmPool = true,
            PoolRoot = PoolRoot,
            MaxConcurrentRuns = 1,
            InstallRules = [("package-lock.json", "exit 3")],
        };

        var first = await VerifyAsync(verifier, commit);
        var second = await VerifyAsync(verifier, commit);

        Assert.False(first.Result.Passed);
        Assert.Equal(3, first.Result.ExitCode);
        Assert.Contains(first.Result.OutputTail, l => l.Contains("Dependency install failed", StringComparison.Ordinal));
        Assert.False(second.Result.Passed);
        Assert.Equal(3, second.Result.ExitCode);
        var slot = Assert.Single(SlotDirectories());
        Assert.False(File.Exists(Path.Combine(slot, DependencyInstall.StampFolder, "_root.sha256")));
    }

    [Fact]
    public async Task Concurrent_runs_use_different_slots()
    {
        var verifier = NewVerifier(maxConcurrentRuns: 2);

        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => verifier.VerifyAsync(
            _repo.Path, _repo.InitialCommit, Path.Combine(_data.Path, "verify", "run"), SlowPass,
            TimeSpan.FromSeconds(60), _ => ValueTask.CompletedTask, CancellationToken.None)));

        Assert.All(results, r => Assert.True(r.Passed, string.Join('\n', r.OutputTail)));
        Assert.Equal(2, SlotDirectories().Length);
    }

    [Fact]
    public async Task One_slot_serializes_the_runs_and_still_reuses_it()
    {
        var verifier = NewVerifier(maxConcurrentRuns: 1);

        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => verifier.VerifyAsync(
            _repo.Path, _repo.InitialCommit, Path.Combine(_data.Path, "verify", "run"), NodeCommand,
            TimeSpan.FromSeconds(60), _ => ValueTask.CompletedTask, CancellationToken.None)));

        Assert.All(results, r => Assert.True(r.Passed, string.Join('\n', r.OutputTail)));
        Assert.Single(SlotDirectories());
    }

    [Fact]
    public async Task Prewarm_prepares_a_slot_at_the_commit_and_installs_so_the_run_installs_nothing()
    {
        var commit = await CommitLockfileAsync("{ \"v\": 1 }");
        var verifier = NewVerifier(maxConcurrentRuns: 2);

        await verifier.PrewarmAsync(_repo.Path, commit, Path.Combine(_data.Path, "verify", "run"), NodeCommand, CancellationToken.None);

        var slot = Assert.Single(SlotDirectories());
        Assert.True(File.Exists(Path.Combine(slot, ".git")));
        Assert.True(File.Exists(Path.Combine(slot, "package-lock.json")));
        Assert.True(Directory.Exists(Path.Combine(slot, "node_modules")));

        var run = await VerifyAsync(verifier, commit);

        Assert.True(run.Result.Passed, string.Join('\n', run.Result.OutputTail));
        Assert.Equal(0, run.Installs);
        Assert.Single(SlotDirectories());
    }

    [Fact]
    public async Task Prewarm_without_a_command_only_checks_the_commit_out()
    {
        var commit = await CommitLockfileAsync("{ \"v\": 1 }");
        var verifier = NewVerifier(maxConcurrentRuns: 2);

        await verifier.PrewarmAsync(_repo.Path, commit, Path.Combine(_data.Path, "verify", "run"), null, CancellationToken.None);

        var slot = Assert.Single(SlotDirectories());
        Assert.True(File.Exists(Path.Combine(slot, "package-lock.json")));
        Assert.False(Directory.Exists(Path.Combine(slot, "node_modules")));
    }

    [Fact]
    public async Task Prewarm_does_nothing_with_a_single_run_slot_or_without_the_pool()
    {
        var commit = await CommitLockfileAsync("{ \"v\": 1 }");

        await NewVerifier(maxConcurrentRuns: 1).PrewarmAsync(
            _repo.Path, commit, Path.Combine(_data.Path, "verify", "run"), NodeCommand, CancellationToken.None);
        await NewVerifier(maxConcurrentRuns: 2, warmPool: false).PrewarmAsync(
            _repo.Path, commit, Path.Combine(_data.Path, "verify", "run"), NodeCommand, CancellationToken.None);

        Assert.False(Directory.Exists(PoolRoot));
    }

    [Fact]
    public async Task Without_the_warm_pool_no_slot_is_created()
    {
        var verifier = NewVerifier(warmPool: false);

        var run = await VerifyAsync(verifier, _repo.InitialCommit);

        Assert.True(run.Result.Passed, string.Join('\n', run.Result.OutputTail));
        Assert.False(Directory.Exists(PoolRoot));
        Assert.False(Directory.Exists(Path.Combine(_data.Path, "verify", "run")));
    }
}
