using System.Diagnostics;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Verification;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Checks that the tests a bug fix brought fail without the fix.</summary>
internal sealed class ReproStep(
    JobEventLog eventLog, WorktreeManager worktrees, JobVerifier verifier, DataPaths paths, IOptions<CapatazOptions> options, ILogger logger)
{
    /// <summary>
    /// Checks the repro and writes job.repro; returns why it holds the auto-merge, or null. Writes nothing once the job is
    /// cancelled (the caller ends it).
    /// </summary>
    internal async Task<string?> ReproAsync(string jobId, JobCreated job, string commit, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var repro = await CheckReproAsync(jobId, job, commit, ct).ConfigureAwait(false);
        repro = repro with { ElapsedMs = watch.ElapsedMilliseconds };
        if (ct.IsCancellationRequested)
            return null;
        await eventLog.AppendAsync(jobId, JobEventTypes.JobRepro, repro).ConfigureAwait(false);
        return repro.Outcome switch
        {
            ReproOutcomes.NotReproduced => "os testes novos passam sem a correção",
            ReproOutcomes.NoTests => "nenhum teste de reprodução foi escrito",
            ReproOutcomes.Error => "a checagem de reprodução não rodou",
            ReproOutcomes.CompileError when options.Value.Repro.HoldOnCompileError => "os testes novos não compilam sem a correção",
            _ => null,
        };
    }

    /// <summary>
    /// Runs the repro check on the integrated commit. A failure of the check itself is an <see cref="ReproOutcomes.Error"/>
    /// outcome; only a cancellation is rethrown by the caller's token (the outcome is then ignored).
    /// </summary>
    private async Task<ReproChecked> CheckReproAsync(string jobId, JobCreated job, string commit, CancellationToken ct)
    {
        try
        {
            var patterns = RepoConfig.Load(job.RepoPath)?.TestFilePatterns;
            var checker = new ReproChecker(worktrees, verifier, paths, logger);
            return await checker.CheckAsync(
                jobId, job.RepoPath, job.BaseCommit, commit, job.TestCommand!, job.BuildCommand,
                TestFilePatterns.Matcher(patterns), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: the repro check failed", jobId);
            return new ReproChecked(ReproOutcomes.Error, [], null, [], $"The repro check failed: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
            return new ReproChecked(ReproOutcomes.Error, [], null, [], "The repro check was cancelled.");
        }
    }
}
