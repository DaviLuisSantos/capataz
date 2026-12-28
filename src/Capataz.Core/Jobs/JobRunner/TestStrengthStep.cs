using System.Diagnostics;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Measures whether the tests a job was asked to write catch a deliberate break of the code they cover.</summary>
internal sealed class TestStrengthStep(
    JobEventLog eventLog, WorktreeManager worktrees, JobVerifier verifier, DataPaths paths, IOptions<CapatazOptions> options, ILogger logger)
{
    /// <summary>
    /// Writes job.test_strength when the option is on and the job asked for tests. It only informs: it never fails the job
    /// nor holds the auto-merge. Writes nothing once the job is cancelled (the caller ends it).
    /// </summary>
    internal async Task CheckAsync(string jobId, JobCreated job, string commit, CancellationToken ct)
    {
        var settings = options.Value.TestStrength;
        if (!settings.Enabled || string.IsNullOrWhiteSpace(job.TestCommand) || !TestRequestDetector.IsTestRequest(job.Prompt))
            return;

        var watch = Stopwatch.StartNew();
        TestStrengthChecked result;
        try
        {
            var isTestFile = TestFilePatterns.Matcher(RepoConfig.Load(job.RepoPath)?.TestFilePatterns);
            var checker = new TestStrengthChecker(worktrees, verifier, paths, logger);
            result = await checker.CheckAsync(
                jobId, job.RepoPath, job.BaseCommit, commit, job.TestCommand, isTestFile, settings, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: the test strength check failed", jobId);
            result = new TestStrengthChecked(TestStrengthOutcomes.Error, 0, 0, [], $"The test strength check failed: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (!ct.IsCancellationRequested)
            await eventLog.AppendAsync(jobId, JobEventTypes.JobTestStrength, result with { ElapsedMs = watch.ElapsedMilliseconds })
                .ConfigureAwait(false);
    }
}
