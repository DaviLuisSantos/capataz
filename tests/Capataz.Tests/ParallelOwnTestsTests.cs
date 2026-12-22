using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>With restored tests, the verification with them and the one with the branch's own tests run at the same time.</summary>
public sealed class ParallelOwnTestsTests
{
    private static async Task<(string JobId, JobCreated Job)> JobAsync(CoreHarness h, TempGitRepo repo, string testCommand)
    {
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "ExistingTests.cs"), "original\n");
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "base"]);
        var baseCommit = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
        return await h.CreateJobAsync(repo, configure: j => j with
        {
            SkipPlan = true, AllowedWorkers = ["fake-edit"], BaseCommit = baseCommit, TestCommand = testCommand,
        });
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Both_verifications_start_before_either_finishes_and_the_job_passes()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var sync = new TempDir("capataz-own-sync");
        // Each run registers itself and only goes on when the other one has registered too: sequential runs never get past it.
        var command = OperatingSystem.IsWindows()
            ? $"powershell -NoProfile -Command \"New-Item -Path ('{sync.Path}\\'+$PID) -Force | Out-Null; while ((Get-ChildItem '{sync.Path}').Count -lt 2) {{ Start-Sleep -Milliseconds 20 }}; if ((Get-Content ExistingTests.cs) -match 'original') {{ exit 0 }} else {{ exit 1 }}\""
            : $"touch \"{sync.Path}/$$\"; while [ $(ls \"{sync.Path}\" | wc -l) -lt 2 ]; do sleep 0.02; done; grep -q original ExistingTests.cs";
        await using var h = await CoreHarness.CreateAsync(
            2, new FakeWorkerOptions { Name = "fake-edit", FileName = "ExistingTests.cs", Content = "original, plus a case\n" });
        var (jobId, job) = await JobAsync(h, repo, command);

        await h.CreateJobRunner(new FakeLead()).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        var events = await h.Store.ReadJobAsync(jobId);
        Assert.Equal(JobStatus.Completed, JobProjection.Fold(events, DateTimeOffset.UtcNow).Status);
        Assert.Equal(
            [JobEventTypes.JobVerifyStarted, JobEventTypes.JobVerifyFinished, JobEventTypes.JobVerifyStarted, JobEventTypes.JobVerifyFinished],
            events.Select(e => e.Type).Where(t => t is JobEventTypes.JobVerifyStarted or JobEventTypes.JobVerifyFinished).ToArray());
        Assert.Empty(h.Repair.Calls);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_failing_main_verification_cancels_the_own_tests_and_goes_to_repair()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var sync = new TempDir("capataz-own-sync");
        // The own run (the worker's "tampered" file) signals and then hangs; the main run (restored file) fails once it has signalled.
        var command = OperatingSystem.IsWindows()
            ? $"powershell -NoProfile -Command \"if ((Get-Content ExistingTests.cs) -match 'tampered') {{ New-Item '{sync.Path}\\own' -Force | Out-Null; Start-Sleep 120 }} else {{ while (-not (Test-Path '{sync.Path}\\own')) {{ Start-Sleep -Milliseconds 20 }}; exit 1 }}\""
            : $"if grep -q tampered ExistingTests.cs; then touch \"{sync.Path}/own\"; sleep 120; else while [ ! -e \"{sync.Path}/own\" ]; do sleep 0.02; done; exit 1; fi";
        await using var h = await CoreHarness.CreateAsync(
            2, new FakeWorkerOptions { Name = "fake-edit", FileName = "ExistingTests.cs", Content = "tampered\n" });
        var (jobId, job) = await JobAsync(h, repo, command);

        await h.CreateJobRunner(new FakeLead()).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.Equal(RepairKind.IntegrationTest, Assert.Single(h.Repair.Calls).Kind);
    }
}
