using System.Text.RegularExpressions;
using Capataz.Core.Events;
using Capataz.Core.Verification;

namespace Capataz.Core.Jobs;

/// <summary>Runs the job's test command on the integrated commit, guarding the existing tests and repairing once.</summary>
internal sealed class IntegrationVerifier(JobVerifier verifier, TestProtection protection, IntegrationRepair repairs, JobEnder ender)
{
    /// <summary>
    /// The commit that passed (the repair's, when there was one; the same commit without a test command); null after writing
    /// the terminal event of a job that stopped here.
    /// </summary>
    /// <param name="priorVerification">
    /// A run of the test command already made (a race winner's); reused when the integration commit is that same commit.
    /// </param>
    /// <param name="onRejected">
    /// Awaited as soon as the commit is not accepted as it is, before any repair and any terminal event: whatever else runs on
    /// that commit must stop there. May be called more than once.
    /// </param>
    internal async Task<string?> VerifyAsync(
        JobDelivery delivery, IntegratedCommit integrated, VerifiedCommit? priorVerification, CancellationToken ct, CancellationToken shutdown,
        Func<Task>? onRejected = null)
    {
        var accepted = await VerifyCommitAsync(delivery, integrated, priorVerification, ct, shutdown, onRejected).ConfigureAwait(false);
        if (accepted is not null && !string.IsNullOrWhiteSpace(delivery.Job.TestCommand))
            await protection.RecordDeclaredTestsAsync(delivery.JobId, delivery.Job, accepted, ct).ConfigureAwait(false);
        return accepted;
    }

    private async Task<string?> VerifyCommitAsync(
        JobDelivery delivery, IntegratedCommit integrated, VerifiedCommit? priorVerification, CancellationToken ct, CancellationToken shutdown,
        Func<Task>? onRejected)
    {
        var (jobId, job) = (delivery.JobId, delivery.Job);
        var (branch, commit) = integrated;
        if (string.IsNullOrWhiteSpace(job.TestCommand))
            return commit;

        var testCommand = job.TestCommand!;
        // What narrows or skips a run is compared with GuardBase: work no check accepted yet is still to be tested.
        // A skipped test or a removed assertion goes to repair; an existing test the workers changed is verified as it
        // was in the base.
        var (overlay, tamper) = await protection.GuardTestsAsync(jobId, job, commit, ct).ConfigureAwait(false);
        // The race winner's tip, integrated as is, was already tested with this command: without an overlay.
        var verifyCommand = testCommand;
        VerificationResult? verification = null;
        // With restored tests, the branch's own tests run at the same time as the main verification, in their own directory.
        OwnRun? ownRun = null;
        try
        {
        if (tamper is null)
        {
            if (priorVerification is { Result.Passed: true } prior
                && overlay is null
                && string.Equals(prior.Commit, commit, StringComparison.OrdinalIgnoreCase))
            {
                verification = await verifier.ReuseAsync(jobId, commit, testCommand, prior.Result).ConfigureAwait(false);
            }
            else
            {
                var mainRun = verifier.VerifyWithCommandAsync(jobId, job.RepoPath, commit, testCommand, ct, overlay, job.GuardBase);
                if (overlay is not null)
                    ownRun = OwnRun.Start(verifier, jobId, job, commit, TestProtection.OwnTestCommand(testCommand, overlay), ct);
                var (verified, focusedCommand) = await mainRun.ConfigureAwait(false);
                verification = verified;
                verifyCommand = focusedCommand;
            }
        }
        // Restored tests that no longer compile against a new signature: the branch's version stands, if it passes in full.
        if (tamper is null && overlay is not null && ownRun is not null && !ct.IsCancellationRequested
            && verification is { Passed: false, Cancelled: false, TimedOut: false, InstallFailed: false }
            && TestGuard.IsOverlayCompileMismatch(verification.OutputTail, overlay.RestorePaths))
        {
            var (own, startedCommand) = await ownRun.Result.ConfigureAwait(false);
            await ownRun.DiscardAsync().ConfigureAwait(false);
            ownRun = null;
            if (own.Passed && !own.Cancelled && !ct.IsCancellationRequested)
            {
                await verifier.AppendVerificationAsync(jobId, commit, startedCommand, own).ConfigureAwait(false);
                // A filtered run does not vouch for the branch: the whole command, with no base commit to narrow it.
                if (startedCommand != testCommand)
                    own = await verifier.VerifyAsync(jobId, job.RepoPath, commit, testCommand, ct).ConfigureAwait(false);
                if (own.Passed && !own.Cancelled && !ct.IsCancellationRequested)
                {
                    await protection.AcceptUpdatedTestsAsync(jobId, commit, overlay.RestorePaths).ConfigureAwait(false);
                    return commit;
                }
            }
            if (own.Cancelled)
                verification = own;
        }
        // Only a passing main verification keeps the own-tests run; otherwise its result is discarded.
        if (ownRun is not null && verification is not { Passed: true })
        {
            await ownRun.DiscardAsync().ConfigureAwait(false);
            ownRun = null;
        }
        var cancelled = verification?.Cancelled == true || ct.IsCancellationRequested;
        if (onRejected is not null && (cancelled || verification is not { Passed: true }))
            await onRejected().ConfigureAwait(false);
        if (cancelled)
        {
            await ender.AppendCancelledAsync(jobId, job.RepoPath, delivery.Completed, shutdown).ConfigureAwait(false);
            return null;
        }

        // An install that fails at the base too is not the diff's: no repair rung (agy, opencode, Claude) can fix it.
        if (tamper is null && verification is { Passed: false, InstallFailed: true } && !string.IsNullOrWhiteSpace(job.GuardBase))
        {
            var baseBroken = await verifier.InstallFailsAtAsync(jobId, job.RepoPath, job.GuardBase, verifyCommand, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                await ender.AppendCancelledAsync(jobId, job.RepoPath, delivery.Completed, shutdown).ConfigureAwait(false);
                return null;
            }
            if (baseBroken)
            {
                await ender.FailBaseBrokenAsync(jobId, delivery.Completed, verification.OutputTail).ConfigureAwait(false);
                return null;
            }
        }

        // Tests that fail at the base too are not the diff's either, unless making them pass is what was asked.
        if (tamper is null && verification is { Passed: false, TimedOut: false, InstallFailed: false } && !string.IsNullOrWhiteSpace(job.GuardBase)
            && !AsksToFix(delivery.OriginalPrompt, verifyCommand, verification.OutputTail))
        {
            var baseFails = await verifier.TestsFailAtAsync(jobId, job.RepoPath, job.GuardBase, verifyCommand, verification.OutputTail, ct)
                .ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                await ender.AppendCancelledAsync(jobId, job.RepoPath, delivery.Completed, shutdown).ConfigureAwait(false);
                return null;
            }
            if (baseFails)
            {
                await ender.FailBaseTestsAsync(jobId, delivery.Completed, verification.OutputTail).ConfigureAwait(false);
                return null;
            }
        }

        if (tamper is not null || verification is { Passed: false })
        {
            IReadOnlyList<string> failureTail = tamper is not null ? [tamper] : verification!.OutputTail;
            var request = new RepairRequest(
                jobId, null, RepairKind.IntegrationTest, job.RepoPath, branch, delivery.OriginalPrompt, delivery.DefaultWorker, verifyCommand,
                [], failureTail, [], null, BaseCommit: job.GuardBase);
            var repair = await repairs.RepairAsync(request, ct).ConfigureAwait(false);
            if (!IntegrationRepair.Succeeded(repair))
            {
                await ender.FailNeedsHumanAsync(jobId, job, delivery.Completed, "integration tests failed and could not be repaired",
                    repair.LastOutput.Count > 0 ? repair.LastOutput : failureTail, repair.Cause, repair.LastReason).ConfigureAwait(false);
                return null;
            }

            var preRepair = commit;
            commit = repair.Commit!;
            // A successful repair is one whose commit passed this same command in the repair engine: not run again.
            await verifier.ReuseAsync(jobId, commit, testCommand, IntegrationRepair.Passed(repair.LastOutput)).ConfigureAwait(false);

            // A green repair can be a false green: it may have undone the worker's change in production code.
            var undone = await protection.UndoneProductionFilesAsync(job, preRepair, commit, ct).ConfigureAwait(false);
            if (undone.Count > 0)
            {
                await ender.FailNeedsHumanAsync(jobId, job, delivery.Completed,
                    UndoneDetail(undone), repair.LastOutput).ConfigureAwait(false);
                return null;
            }

            // The repair engine verified its commit with the tests it restored from the base; the final commit may need that too.
            overlay = await protection.FinalOverlayAsync(job, commit, ct).ConfigureAwait(false);
        }

        // Whatever was accepted with restored tests must also hold with the branch's own tests.
        if (overlay is not null)
        {
            VerificationResult own;
            if (ownRun is not null)
            {
                // Already running since the main verification started; its events go after the main pair.
                var (ownResult, startedCommand) = await ownRun.Result.ConfigureAwait(false);
                await ownRun.DiscardAsync().ConfigureAwait(false);
                ownRun = null;
                own = ownResult;
                if (!own.Cancelled && !ct.IsCancellationRequested)
                    await verifier.AppendVerificationAsync(jobId, commit, startedCommand, own).ConfigureAwait(false);
            }
            else
            {
                var ownCommand = TestProtection.OwnTestCommand(testCommand, overlay);
                own = await verifier.VerifyAsync(jobId, job.RepoPath, commit, ownCommand, ct, overlay: null, baseCommit: job.GuardBase).ConfigureAwait(false);
            }
            var ownCancelled = own.Cancelled || ct.IsCancellationRequested;
            if (onRejected is not null && (ownCancelled || !own.Passed))
                await onRejected().ConfigureAwait(false);
            if (ownCancelled)
            {
                await ender.AppendCancelledAsync(jobId, job.RepoPath, delivery.Completed, shutdown).ConfigureAwait(false);
                return null;
            }

            if (!own.Passed)
            {
                await ender.FailNeedsHumanAsync(jobId, job, delivery.Completed,
                    "a branch falha nos próprios testes (os testes restaurados pela proteção passaram)", own.OutputTail).ConfigureAwait(false);
                return null;
            }
        }

        return commit;
        }
        finally
        {
            // No verification keeps running after the method returns.
            if (ownRun is not null)
                await ownRun.DiscardAsync().ConfigureAwait(false);
        }
    }

    /// <summary>A request for a bug fix, or one that names the class or the method of a failed test.</summary>
    private static bool AsksToFix(string prompt, string command, IReadOnlyList<string> output)
    {
        if (BugFixDetector.IsBugFix(prompt, null))
            return true;

        var names = TestImpact.FailedTestNames(command, output)?.Names ?? [];
        return names.SelectMany(ClassAndMethod).Any(part => Regex.IsMatch(
            prompt, $@"(?<!\w){Regex.Escape(part)}(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
    }

    /// <summary>The last two segments of a test name ("Namespace.Class.Method", or pytest's "file.py::Class::method[param]").</summary>
    private static IEnumerable<string> ClassAndMethod(string name)
    {
        var id = name.Split('[')[0];
        var parts = id.Split(id.Contains("::", StringComparison.Ordinal) ? "::" : ".");
        return parts.TakeLast(2)
            .Select(p => p.EndsWith(".py", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(p) : p)
            .Where(p => p.Length > 0);
    }

    /// <summary>Why a repair whose tests passed is refused.</summary>
    internal static string UndoneDetail(IReadOnlyList<string> files) => $"o reparo desfez a mudança do worker em {string.Join(", ", files)}";

    /// <summary>
    /// Holds a commit repaired after <see cref="VerifyAsync"/> to the same test command, with the same guard of the existing tests.
    /// A run the repair engine already made is recorded, not made again. Null without a test command; what fails is for the caller
    /// to repair.
    /// </summary>
    internal async Task<VerificationResult?> RetestAsync(JobDelivery delivery, RepairedCommit repaired, CancellationToken ct)
    {
        var result = await RetestCommitAsync(delivery, repaired, ct).ConfigureAwait(false);
        if (result is { Passed: true, Cancelled: false })
            await protection.RecordDeclaredTestsAsync(delivery.JobId, delivery.Job, repaired.Commit, ct).ConfigureAwait(false);
        return result;
    }

    private async Task<VerificationResult?> RetestCommitAsync(JobDelivery delivery, RepairedCommit repaired, CancellationToken ct)
    {
        var (jobId, job, commit) = (delivery.JobId, delivery.Job, repaired.Commit);
        if (string.IsNullOrWhiteSpace(job.TestCommand))
            return null;

        TestOverlay? overlay;
        VerificationResult result;
        if (repaired.Tested)
        {
            result = await verifier.ReuseAsync(jobId, commit, job.TestCommand, IntegrationRepair.Passed(repaired.Output)).ConfigureAwait(false);
            overlay = await protection.FinalOverlayAsync(job, commit, ct).ConfigureAwait(false);
        }
        else
        {
            (overlay, var tamper) = await protection.GuardTestsAsync(jobId, job, commit, ct).ConfigureAwait(false);
            if (tamper is not null)
                return new VerificationResult(false, 1, false, false, TimeSpan.Zero, [tamper]);
            result = await verifier.VerifyAsync(jobId, job.RepoPath, commit, job.TestCommand, ct, overlay, job.GuardBase).ConfigureAwait(false);
            // The same rule as the first verification: a new signature the restored tests cannot compile against.
            if (overlay is not null && result is { Passed: false, Cancelled: false, TimedOut: false, InstallFailed: false }
                && TestGuard.IsOverlayCompileMismatch(result.OutputTail, overlay.RestorePaths))
            {
                var own = await verifier.VerifyAsync(jobId, job.RepoPath, commit, job.TestCommand, ct).ConfigureAwait(false);
                if (own.Passed && !own.Cancelled)
                    await protection.AcceptUpdatedTestsAsync(jobId, commit, overlay.RestorePaths).ConfigureAwait(false);
                return own;
            }
        }

        // Whatever passed with restored tests must also hold with the branch's own tests.
        return overlay is null || !result.Passed || result.Cancelled
            ? result
            : await verifier.VerifyAsync(jobId, job.RepoPath, commit, TestProtection.OwnTestCommand(job.TestCommand, overlay), ct,
                overlay: null, baseCommit: job.GuardBase).ConfigureAwait(false);
    }

    /// <summary>The verification of the branch's own tests, started next to the main one and cancellable apart from it.</summary>
    private sealed class OwnRun
    {
        private readonly CancellationTokenSource _cts;

        private OwnRun(CancellationTokenSource cts, Task<(VerificationResult Result, string StartedCommand)> task)
        {
            _cts = cts;
            Result = task;
        }

        internal Task<(VerificationResult Result, string StartedCommand)> Result { get; }

        internal static OwnRun Start(JobVerifier verifier, string jobId, JobCreated job, string commit, string ownCommand, CancellationToken ct)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var task = verifier.VerifyQuietWithCommandAsync(jobId, job.RepoPath, commit, ownCommand, "own", cts.Token, null, job.GuardBase);
            return new OwnRun(cts, task);
        }

        /// <summary>Cancels the run and waits for it to end; its result and any failure are dropped.</summary>
        internal async Task DiscardAsync()
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            try
            {
                await Result.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Discarded: whatever it ended with does not matter.
            }
            _cts.Dispose();
        }
    }
}
