using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Persistence;
using Capataz.Core.Verification;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Compares what a job changed in the tests and in the production code with its base (see <see cref="TestGuard"/>).</summary>
internal sealed class TestProtection(
    JobEventLog eventLog, IEventStore store, WorktreeManager worktrees, IOptions<CapatazOptions> options, ILogger logger)
{
    /// <summary>The predicate that tells which paths of the repository are tests (its own patterns, else the defaults).</summary>
    private static Func<string, bool> TestMatcher(string repoPath)
    {
        try
        {
            return TestFilePatterns.Matcher(RepoConfig.Load(repoPath)?.TestFilePatterns);
        }
        catch (InvalidDataException)
        {
            return TestFilePatterns.Matcher(null);
        }
    }

    /// <summary>
    /// Looks at what the job changed in its tests (<see cref="JobCreated.GuardBase"/> to <paramref name="commit"/>). Returns the overlay that brings
    /// the existing tests back to the base for the verification, and the reason when a test was switched off or lost an
    /// assertion. Writes tests.guarded when it finds anything; a failure of the inspection only turns the guard off.
    /// </summary>
    internal async Task<(TestOverlay? Overlay, string? Tamper)> GuardTestsAsync(
        string jobId, JobCreated job, string commit, CancellationToken ct)
    {
        var o = options.Value;
        // CI files and orphan lockfiles are flagged like a tampered test. The lockfiles the dependency sync wrote always
        // come with a changed manifest, so they pass.
        var protect = ProtectedFiles.For(o.ProtectedFiles, await RequestsAsync(job, ct).ConfigureAwait(false));
        if (!o.TestGuard && protect is null)
            return (null, null);
        try
        {
            var report = await TestGuard.InspectAsync(
                worktrees, job.RepoPath, job.GuardBase, commit, o.TestGuard ? TestMatcher(job.RepoPath) : _ => false, ct, protect,
                job.TestsMayChange)
                .ConfigureAwait(false);
            var overlay = report.Overlay(job.GuardBase);
            if (overlay is null && !report.Tampered)
                return (null, null);

            await eventLog.AppendAsync(jobId, EventTypes.TestsGuarded,
                new TestsGuarded(overlay?.RestorePaths ?? [], [.. report.Findings.Select(f => $"{f.File}: {f.Kind}")])).ConfigureAwait(false);
            return (overlay, report.Tampered ? TestGuard.Describe(report) : null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: the test guard could not inspect the integration", jobId);
            return (null, null);
        }
    }

    /// <summary>What was asked for in the work compared with <see cref="JobCreated.GuardBase"/>: also the earlier requests, when it includes theirs.</summary>
    private async Task<string> RequestsAsync(JobCreated job, CancellationToken ct) =>
        job.TestBase is not null
            && await ConversationBuilder.BuildAsync(store, job.ContinuesFrom, int.MaxValue, ct).ConfigureAwait(false) is { } conversation
            ? string.Join("\n\n", [job.Prompt, .. conversation.Requests])
            : job.Prompt;

    /// <summary>Records that the branch's version of the existing tests was accepted instead of the restored one.</summary>
    internal async Task AcceptUpdatedTestsAsync(string jobId, string commit, IReadOnlyList<string> files)
    {
        var warning = "testes existentes não compilavam contra a assinatura nova; a versão da branch, que passou inteira, "
            + $"foi aceita: {string.Join(", ", files)}";
        await eventLog.AppendAsync(jobId, JobEventTypes.TestsUpdated, new TestsUpdated(commit, files, warning)).ConfigureAwait(false);
    }

    /// <summary>Records the tests the caller said may change that <paramref name="commit"/>, already verified, does change.</summary>
    internal async Task RecordDeclaredTestsAsync(string jobId, JobCreated job, string commit, CancellationToken ct)
    {
        if (job.TestsMayChange is not { Count: > 0 } mayChange || !options.Value.TestGuard)
            return;
        try
        {
            var files = (await TestGuard.InspectAsync(
                worktrees, job.RepoPath, job.GuardBase, commit, TestMatcher(job.RepoPath), ct, mayChange: mayChange).ConfigureAwait(false)).DeclaredTests;
            if (files.Count > 0)
                await eventLog.AppendAsync(jobId, JobEventTypes.TestsUpdated, new TestsUpdated(commit, files,
                    $"testes existentes mudados com autorização do pedido, confira no diff: {string.Join(", ", files)}")).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: could not list the tests the request allowed to change", jobId);
        }
    }

    /// <summary>
    /// The overlay that bringing the existing tests back to the base needs on <paramref name="commit"/>, or null (also when the
    /// inspection fails). Writes no event.
    /// </summary>
    internal async Task<TestOverlay?> FinalOverlayAsync(JobCreated job, string commit, CancellationToken ct)
    {
        var o = options.Value;
        if (!o.TestGuard)
            return null;
        try
        {
            var report = await TestGuard.InspectAsync(
                worktrees, job.RepoPath, job.GuardBase, commit, TestMatcher(job.RepoPath), ct, mayChange: job.TestsMayChange).ConfigureAwait(false);
            return report.Overlay(job.GuardBase);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The test guard could not inspect the repaired commit {Commit}", commit);
            return null;
        }
    }

    /// <summary>
    /// The test command narrowed to the test classes the overlay restores; the whole command when they cannot be named in a
    /// filter.
    /// </summary>
    internal static string OwnTestCommand(string testCommand, TestOverlay overlay)
    {
        var trimmed = testCommand.Trim();
        if (!JobVerifier.IsPlainDotnetCommand(trimmed)
            || !trimmed.StartsWith("dotnet test", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("--filter", StringComparison.OrdinalIgnoreCase))
            return testCommand;

        var csFiles = new List<string>();
        foreach (var path in overlay.RestorePaths)
        {
            if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                csFiles.Add(path);
            else if (!path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(".jsx", StringComparison.OrdinalIgnoreCase))
                return testCommand;
        }

        if (csFiles.Count == 0)
            return testCommand;

        var stems = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in csFiles)
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrEmpty(stem)
                || (!stem.EndsWith("Test", StringComparison.Ordinal) && !stem.EndsWith("Tests", StringComparison.Ordinal))
                || stem.Any(c => !char.IsLetterOrDigit(c) && c != '_'))
                return testCommand;
            if (seen.Add(stem))
                stems.Add(stem);
        }

        var filter = string.Join('|', stems.Select(s => $"FullyQualifiedName~{s}"));
        return $"{trimmed} --filter \"{filter}\"";
    }

    /// <summary>
    /// The production (non-test) files the workers changed up to <paramref name="beforeRepair"/> that the repair brought back
    /// to the job's base. Empty when there are none or the comparison fails.
    /// </summary>
    internal async Task<IReadOnlyList<string>> UndoneProductionFilesAsync(
        JobCreated job, string beforeRepair, string afterRepair, CancellationToken ct)
    {
        try
        {
            var isTest = TestMatcher(job.RepoPath);
            var before = ChangedPaths(await worktrees.DiffNameStatusAsync(job.RepoPath, job.BaseCommit, beforeRepair, ct).ConfigureAwait(false));
            var after = ChangedPaths(await worktrees.DiffNameStatusAsync(job.RepoPath, job.BaseCommit, afterRepair, ct).ConfigureAwait(false));
            return [.. before.Where(p => !isTest(p) && !after.Contains(p)).Order(StringComparer.Ordinal)];
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not compare the repair with the commit it started from");
            return [];
        }
    }

    /// <summary>The paths of a <c>git diff --name-status</c> output (the new path of a rename).</summary>
    private static HashSet<string> ChangedPaths(string nameStatus) =>
        [.. nameStatus.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('\t')[^1].Replace('\\', '/'))];

    /// <summary>The existing tests the branch modified or deleted without being told it may, for the critic; null when there are none.</summary>
    internal async Task<IReadOnlyList<string>?> ModifiedTestsAsync(JobCreated job, string branch, CancellationToken ct)
    {
        if (!options.Value.TestGuard)
            return null;
        try
        {
            var report = await TestGuard.InspectAsync(
                worktrees, job.RepoPath, job.GuardBase, branch, TestMatcher(job.RepoPath), ct, mayChange: job.TestsMayChange).ConfigureAwait(false);
            return report.TouchesExistingTests ? [.. report.ModifiedTests, .. report.DeletedTests] : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not list the tests that branch {Branch} modified", branch);
            return null;
        }
    }
}
