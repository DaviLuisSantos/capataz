using System.Diagnostics;
using Capataz.Core.Git;
using Capataz.Core.Verification;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class VerifierGateTests
{
    /// <summary>A verification command that takes about two seconds and passes.</summary>
    private static readonly string SlowPass = OperatingSystem.IsWindows() ? "ping -n 3 127.0.0.1 >nul" : "sleep 2";

    private static async Task<(TimeSpan Elapsed, VerificationResult[] Results)> RunThreeAsync(int maxConcurrentRuns)
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-gate");
        var verifier = new Verifier(new WorktreeManager(repo.Git)) { MaxConcurrentRuns = maxConcurrentRuns };
        var clock = Stopwatch.StartNew();
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(i => verifier.VerifyAsync(
            repo.Path, repo.InitialCommit, Path.Combine(data.Path, $"v{i}"), SlowPass,
            TimeSpan.FromSeconds(60), _ => ValueTask.CompletedTask, CancellationToken.None)));
        return (clock.Elapsed, results);
    }

    [Fact]
    public async Task One_slot_runs_the_verifications_one_after_another()
    {
        var (elapsed, results) = await RunThreeAsync(1);

        Assert.All(results, r => Assert.True(r.Passed, string.Join('\n', r.OutputTail)));
        // Three ~2 s commands in a single slot cannot finish in much less than 6 s.
        Assert.True(elapsed >= TimeSpan.FromSeconds(4), $"took {elapsed}");
    }

    [Fact]
    public async Task Waiting_for_a_slot_does_not_count_against_the_timeout()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-gate");
        var verifier = new Verifier(new WorktreeManager(repo.Git)) { MaxConcurrentRuns = 1 };

        // Each run gets 10 s; queued behind two ~2 s runs, the third still passes.
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(i => verifier.VerifyAsync(
            repo.Path, repo.InitialCommit, Path.Combine(data.Path, $"t{i}"), SlowPass,
            TimeSpan.FromSeconds(10), _ => ValueTask.CompletedTask, CancellationToken.None)));

        Assert.All(results, r => Assert.False(r.TimedOut));
    }

    [Fact]
    public async Task Warm_pool_with_one_slot_also_waits_without_counting_against_the_timeout()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-gate");
        var verifier = new Verifier(new WorktreeManager(repo.Git))
        {
            MaxConcurrentRuns = 1,
            WarmPool = true,
            PoolRoot = Path.Combine(data.Path, "pool"),
        };

        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(i => verifier.VerifyAsync(
            repo.Path, repo.InitialCommit, Path.Combine(data.Path, $"p{i}"), SlowPass,
            TimeSpan.FromSeconds(10), _ => ValueTask.CompletedTask, CancellationToken.None)));

        Assert.All(results, r => Assert.True(r.Passed, string.Join('\n', r.OutputTail)));
        Assert.Single(Directory.GetDirectories(Directory.GetDirectories(Path.Combine(data.Path, "pool")).Single()));
    }
}
