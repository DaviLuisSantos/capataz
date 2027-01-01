using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Capataz.Core.Config;
using Capataz.Core.Git;
using Capataz.Core.Processes;
using InstallStep = Capataz.Core.Verification.DependencyInstall.InstallStep;

namespace Capataz.Core.Verification;

/// <param name="InstallFailed">The dependency install (or the .NET restore) failed, so the command itself never ran.</param>
public sealed record VerificationResult(
    bool Passed,
    int ExitCode,
    bool TimedOut,
    bool Cancelled,
    TimeSpan Duration,
    IReadOnlyList<string> OutputTail,
    bool InstallFailed = false);

/// <summary>
/// Runs the test command in a fresh, clean worktree checked out at the task commit, after installing the dependencies
/// it needs (<see cref="DependencyInstall"/>). With <see cref="WarmPool"/> the worktrees are persistent slots that are
/// reset to the commit instead of being created and deleted every time.
/// </summary>
public sealed class Verifier(WorktreeManager worktrees)
{
    public int TailLines { get; init; } = 40;

    /// <summary>
    /// Lines that say what failed, kept from the whole output of a failed run and put before the tail
    /// (<see cref="FailureDigest"/>); 0 = only the tail.
    /// </summary>
    public int FailureLines { get; init; } = 18;

    /// <summary>
    /// Verifications (build/test commands) running at once across every task, repair and integration; 0 = no limit.
    /// Builds are the heaviest part of a task, so workers can outnumber them. Waiting for a slot does not count
    /// against the command's timeout.
    /// </summary>
    public int MaxConcurrentRuns { get; init; }

    /// <summary>
    /// Persistent verification worktrees (<c>verify-pool/{repoHash}/{slot}</c>), one set per repository with
    /// <see cref="MaxConcurrentRuns"/> slots (no limit = as many as run at once, at least 1). Each run checks the commit
    /// out in a free slot and cleans it, keeping <c>node_modules</c>, <c>obj</c> and <c>bin</c>; the dependency install
    /// is skipped while the lockfile is the one the slot was installed from. Off = a new worktree per run, as before.
    /// </summary>
    /// <remarks>
    /// Build output stays per slot because each slot is its own checkout; <see cref="DotnetSlotArtifacts"/> also moves
    /// it into a per-slot MSBuild artifacts folder without touching repository files.
    /// </remarks>
    public bool WarmPool { get; init; }

    /// <summary>
    /// A recognized .NET command (<see cref="DotnetVerify"/>) gets an explicit <c>dotnet restore</c> first and runs
    /// with <c>--no-restore</c>; in a <see cref="WarmPool"/> slot the restore is skipped while the restore inputs
    /// (projects, props, lockfiles...) are the ones it ran from. Other commands run untouched.
    /// </summary>
    public bool DotnetSharedRestore { get; init; }

    /// <summary>
    /// In a <see cref="WarmPool"/> slot, a recognized .NET command builds with
    /// <c>-p:ArtifactsPath=&lt;slot&gt;/.capataz-artifacts</c>, so its outputs persist per slot across verifications.
    /// </summary>
    public bool DotnetSlotArtifacts { get; init; }

    /// <summary>
    /// A step between the setup of the clean worktree and the test command, given the repository and the worktree; not Ok
    /// fails the verification with its tail, and the command does not run. Never called by <see cref="InstallAsync"/>.
    /// </summary>
    public Func<string, string, CancellationToken, Task<(bool Ok, IReadOnlyList<string> Tail)>>? PreVerify { get; init; }

    /// <summary>
    /// Folder of the pool. Null = <c>verify-pool</c> next to the per-run folders, that is, inside the folder that
    /// holds the <c>verifyPath</c> given to <see cref="VerifyAsync"/>.
    /// </summary>
    public string? PoolRoot { get; init; }

    private SemaphoreSlim? _gate;

    private SemaphoreSlim? Gate => MaxConcurrentRuns <= 0
        ? null
        : LazyInitializer.EnsureInitialized(ref _gate, () => new SemaphoreSlim(MaxConcurrentRuns, MaxConcurrentRuns));

    private readonly ConcurrentDictionary<string, SlotSet> _pools = new();

    /// <summary>Null = <see cref="DependencyInstall.DefaultRules"/>.</summary>
    public IReadOnlyList<(string Lockfile, string Command)>? InstallRules { get; init; }

    private static readonly IReadOnlyDictionary<string, string?> Environment = ToolEnvironment.Clean;

    /// <param name="afterRun">
    /// Called with the worktree path once the command ran, passed or not, while its files are still there (before the slot
    /// is reused or the worktree removed). What it throws is reported through <paramref name="onOutput"/> and does not
    /// change the result.
    /// </param>
    public Task<VerificationResult> VerifyAsync(
        string repo,
        string commit,
        string verifyPath,
        string command,
        TimeSpan timeout,
        Func<OutputLine, ValueTask> onOutput,
        CancellationToken cancellationToken,
        TestOverlay? overlay = null,
        Func<string, CancellationToken, Task>? afterRun = null)
        => RunAsync(repo, commit, verifyPath, command, timeout, onOutput, overlay, installOnly: false, afterRun, cancellationToken);

    /// <summary>
    /// Only the preparation <see cref="VerifyAsync"/> makes before the command: worktree setup, dependency install and
    /// .NET restore, in the same kind of worktree (a pool slot with <see cref="WarmPool"/>). Passed = everything installed;
    /// <see cref="VerificationResult.InstallFailed"/> tells an install that failed. The command itself does not run.
    /// </summary>
    public Task<VerificationResult> InstallAsync(
        string repo, string commit, string verifyPath, string command, TimeSpan timeout, CancellationToken cancellationToken)
        => RunAsync(repo, commit, verifyPath, command, timeout, _ => ValueTask.CompletedTask, overlay: null, installOnly: true, afterRun: null, cancellationToken);

    private async Task<VerificationResult> RunAsync(
        string repo, string commit, string verifyPath, string command, TimeSpan timeout,
        Func<OutputLine, ValueTask> onOutput, TestOverlay? overlay, bool installOnly,
        Func<string, CancellationToken, Task>? afterRun, CancellationToken cancellationToken)
    {
        if (WarmPool)
            return await VerifyPooledAsync(repo, commit, verifyPath, command, timeout, onOutput, overlay, installOnly, afterRun, cancellationToken).ConfigureAwait(false);

        var gate = Gate;
        if (gate is null)
            return await VerifyCoreAsync(repo, commit, verifyPath, command, timeout, onOutput, overlay, installOnly, afterRun, cancellationToken).ConfigureAwait(false);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await VerifyCoreAsync(repo, commit, verifyPath, command, timeout, onOutput, overlay, installOnly, afterRun, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Gets a pool slot ready for <paramref name="commit"/> ahead of the verification: the checkout is reset and the
    /// dependencies are installed, so the real run only builds and tests. Best effort: it does nothing without
    /// <see cref="WarmPool"/>, never holds a slot when <see cref="MaxConcurrentRuns"/> is 1 (a real run would wait
    /// for it), skips when every slot is busy, and never fails the caller.
    /// </summary>
    public async Task PrewarmAsync(
        string repo, string commit, string verifyPath, string? command, CancellationToken ct)
    {
        if (!WarmPool || MaxConcurrentRuns == 1)
            return;

        var repoHash = RepoHash(repo);
        var slots = _pools.GetOrAdd(repoHash, _ => new SlotSet(MaxConcurrentRuns));
        var slot = slots.TryAcquire();
        if (slot is null)
            return;
        try
        {
            var root = PoolRoot ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(verifyPath))!, "verify-pool");
            var slotPath = Path.Combine(root, repoHash, slot.Value.ToString(CultureInfo.InvariantCulture));
            await PrepareSlotAsync(repo, slotPath, commit, ct).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(command))
                return;
            foreach (var step in DependencyInstall.PlanSteps(slotPath, command, InstallRules))
            {
                if (DependencyInstall.IsUpToDate(slotPath, step))
                    continue;
                DependencyInstall.ClearStamp(slotPath, step);
                var installed = await ProcessRunner.RunAsync(
                    Shell.Command(step.Command, Path.Combine(slotPath, step.Directory), Environment),
                    _ => ValueTask.CompletedTask,
                    TimeSpan.FromMinutes(10),
                    ct).ConfigureAwait(false);
                if (installed.TimedOut || installed.Cancelled || installed.ExitCode != 0)
                    return;
                DependencyInstall.WriteStamp(slotPath, step);
            }

            if (DotnetPlan(command, slotPath, pooled: true) is { RestoreCommands.Count: > 0 } plan
                && !DotnetVerify.IsRestoreUpToDate(slotPath, plan.RestoreCommands, ArtifactsFor(slotPath, pooled: true)))
            {
                DotnetVerify.ClearRestoreStamp(slotPath);
                foreach (var restore in plan.RestoreCommands)
                {
                    var restored = await ProcessRunner.RunAsync(
                        Shell.Command(restore, slotPath, Environment), _ => ValueTask.CompletedTask, TimeSpan.FromMinutes(10), ct)
                        .ConfigureAwait(false);
                    if (restored.TimedOut || restored.Cancelled || restored.ExitCode != 0)
                        return;
                }
                DotnetVerify.WriteRestoreStamp(slotPath, plan.RestoreCommands);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Warming is an optimization: the real run prepares the slot itself.
        }
        finally
        {
            slots.Release(slot.Value);
        }
    }

    private async Task<VerificationResult> VerifyCoreAsync(
        string repo,
        string commit,
        string verifyPath,
        string command,
        TimeSpan timeout,
        Func<OutputLine, ValueTask> onOutput,
        TestOverlay? overlay,
        bool installOnly,
        Func<string, CancellationToken, Task>? afterRun,
        CancellationToken cancellationToken)
    {
        if (Directory.Exists(verifyPath))
            await worktrees.RemoveWorktreeAsync(repo, verifyPath, CancellationToken.None).ConfigureAwait(false);
        await worktrees.CreateDetachedWorktreeAsync(repo, verifyPath, commit, cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunInWorktreeAsync(repo, verifyPath, command, timeout, onOutput, pooled: false, overlay, installOnly, afterRun, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await worktrees.RemoveWorktreeAsync(repo, verifyPath, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<VerificationResult> VerifyPooledAsync(
        string repo,
        string commit,
        string verifyPath,
        string command,
        TimeSpan timeout,
        Func<OutputLine, ValueTask> onOutput,
        TestOverlay? overlay,
        bool installOnly,
        Func<string, CancellationToken, Task>? afterRun,
        CancellationToken cancellationToken)
    {
        var repoHash = RepoHash(repo);
        var slots = _pools.GetOrAdd(repoHash, _ => new SlotSet(MaxConcurrentRuns));
        var slot = await slots.AcquireAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var root = PoolRoot ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(verifyPath))!, "verify-pool");
            var slotPath = Path.Combine(root, repoHash, slot.ToString(CultureInfo.InvariantCulture));

            // The checkout and the clean-up are the heavy part and need no run slot: they happen before the gate.
            await PrepareSlotAsync(repo, slotPath, commit, cancellationToken).ConfigureAwait(false);

            var gate = Gate;
            if (gate is not null)
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await RunInWorktreeAsync(repo, slotPath, command, timeout, onOutput, pooled: true, overlay, installOnly, afterRun, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate?.Release();
            }
        }
        finally
        {
            slots.Release(slot);
        }
    }

    /// <summary>Resets the slot to a clean checkout of <paramref name="commit"/>, creating (or recreating) it when needed.</summary>
    private async Task PrepareSlotAsync(string repo, string slotPath, string commit, CancellationToken ct)
    {
        if (File.Exists(Path.Combine(slotPath, ".git")))
        {
            try
            {
                await worktrees.ResetWorktreeAsync(slotPath, commit, ct).ConfigureAwait(false);
                return;
            }
            catch (GitException)
            {
                // A slot git cannot work in any more (moved repository, damaged checkout) is rebuilt from scratch.
            }
        }
        if (Directory.Exists(slotPath))
            await worktrees.RemoveWorktreeAsync(repo, slotPath, CancellationToken.None).ConfigureAwait(false);
        await worktrees.CreateDetachedWorktreeAsync(repo, slotPath, commit, ct).ConfigureAwait(false);
    }

    private string? ArtifactsFor(string workdir, bool pooled) =>
        pooled && DotnetSlotArtifacts ? DotnetVerify.ArtifactsPathFor(workdir) : null;

    /// <summary>The .NET rewrite of <paramref name="command"/> under the current options, or null (run it as given).</summary>
    private DotnetVerify.Plan? DotnetPlan(string? command, string workdir, bool pooled) =>
        string.IsNullOrWhiteSpace(command) ? null : DotnetVerify.Rewrite(command, DotnetSharedRestore, ArtifactsFor(workdir, pooled));

    private static string RepoHash(string repo)
    {
        var full = Path.GetFullPath(repo).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (OperatingSystem.IsWindows())
            full = full.ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..12].ToLowerInvariant();
    }

    private async Task<VerificationResult> RunInWorktreeAsync(
        string repo,
        string workdir,
        string command,
        TimeSpan timeout,
        Func<OutputLine, ValueTask> onOutput,
        bool pooled,
        TestOverlay? overlay,
        bool installOnly,
        Func<string, CancellationToken, Task>? afterRun,
        CancellationToken cancellationToken)
    {
        var tail = new Queue<string>();
        // Failure lines that have already left the tail, each once, the first ones.
        var failures = new List<string>();
        var seenFailures = new HashSet<string>(StringComparer.Ordinal);

        void Keep(string text)
        {
            lock (tail)
            {
                tail.Enqueue(text);
                while (tail.Count > TailLines)
                {
                    var left = tail.Dequeue();
                    if (failures.Count < FailureLines && FailureDigest.IsFailure(left) && seenFailures.Add(left.Trim()))
                        failures.Add(left);
                }
            }
        }

        string[] Output(bool passed)
        {
            lock (tail)
                return passed ? tail.ToArray() : [.. FailureDigest.Compose(failures, tail.ToArray(), FailureLines)];
        }

        Task<ProcessResult> RunAsync(string shellCommand, string directory) => ProcessRunner.RunAsync(
            Shell.Command(shellCommand, directory, Environment),
            line =>
            {
                Keep(line.Text);
                return onOutput(line);
            },
            timeout,
            cancellationToken);

        var installTime = TimeSpan.Zero;
        WorktreeAssets.SyncAdopted(repo, workdir, cancellationToken);
        RepoConfig? repoConfig = null;
        try { repoConfig = RepoConfig.Load(repo); } catch (InvalidDataException) { }
        WorktreeEnvironment? opened;
        try
        {
            opened = WorktreeEnvironment.Open(workdir, repoConfig, problem => onOutput(new OutputLine(OutputStream.StdErr, problem)));
        }
        catch (InvalidDataException ex)
        {
            Keep(ex.Message);
            return new VerificationResult(false, 1, false, false, installTime, tail.ToArray());
        }
        await using var environment = opened;
        if (WorktreeSetup.HasWork(repoConfig, forVerify: true))
        {
            var hook = await WorktreeSetup.RunAsync(
                repo, workdir, repoConfig!.CopyFiles, repoConfig.BeforeVerifyCommand,
                repoConfig.SetupTimeoutSeconds, ct: cancellationToken, copyDirectories: repoConfig.CopyDirectories,
                // Verification never links: the folders of linkDirectories are copied like the others.
                linkDirectories: repoConfig.LinkDirectories ?? []).ConfigureAwait(false);
            installTime += TimeSpan.FromMilliseconds(hook.DurationMs);
            // Not a verdict on the code: whoever asked must not accept it as checked, nor send it back to a worker.
            if (hook.DiskFull)
                throw new IOException($"worktree setup failed: {hook.Error}");
            if (!hook.Succeeded)
            {
                Keep($"Worktree setup failed: {hook.Error}");
                return new VerificationResult(false, 1, false, false, installTime, tail.ToArray());
            }
        }

        // Existing tests the worker changed or deleted go back to the base version, so the run judges the code against
        // the tests it was asked to satisfy. The pooled slot is reset to the commit on the next run.
        if (overlay is { RestorePaths.Count: > 0 })
        {
            try
            {
                await worktrees.RestoreFromCommitAsync(workdir, overlay.BaseCommit, overlay.RestorePaths, cancellationToken).ConfigureAwait(false);
            }
            catch (GitException ex)
            {
                Keep($"Restoring the tests from {overlay.BaseCommit} failed: {ex.Message}");
                return new VerificationResult(false, 1, false, false, installTime, tail.ToArray());
            }
        }

        var steps = DependencyInstall.PlanSteps(workdir, command, InstallRules);

        // A step already installed in this slot from the same lockfile has no result; the others run, side by side
        // when they are independent subfolders of a persistent slot.
        async Task<(InstallStep Step, ProcessResult? Result)> InstallAsync(InstallStep step)
        {
            if (pooled && DependencyInstall.IsUpToDate(workdir, step))
                return (step, null);
            if (pooled)
                DependencyInstall.ClearStamp(workdir, step);
            var installed = await RunAsync(step.Command, Path.Combine(workdir, step.Directory)).ConfigureAwait(false);
            if (pooled && !installed.TimedOut && !installed.Cancelled && installed.ExitCode == 0)
                DependencyInstall.WriteStamp(workdir, step);
            return (step, installed);
        }

        var outcomes = new List<(InstallStep Step, ProcessResult? Result)>();
        if (pooled && steps.Count > 1)
        {
            outcomes.AddRange(await Task.WhenAll(steps.Select(InstallAsync)).ConfigureAwait(false));
            installTime += outcomes.Select(o => o.Result?.Duration ?? TimeSpan.Zero).DefaultIfEmpty().Max();
        }
        else
        {
            foreach (var step in steps)
            {
                var outcome = await InstallAsync(step).ConfigureAwait(false);
                outcomes.Add(outcome);
                installTime += outcome.Result?.Duration ?? TimeSpan.Zero;
                if (outcome.Result is not { } r)
                    continue;
                if (r.TimedOut || r.Cancelled || r.ExitCode != 0)
                    break;
                // The tail reports the test command only.
                lock (tail)
                    tail.Clear();
            }
        }

        foreach (var (step, installed) in outcomes)
        {
            if (installed is null || (!installed.TimedOut && !installed.Cancelled && installed.ExitCode == 0))
                continue;
            Keep($"Dependency install failed: `{step.Command}` in '{(step.Directory.Length == 0 ? "." : step.Directory)}'; the tests did not run.");
            return new VerificationResult(false, installed.ExitCode, installed.TimedOut, installed.Cancelled, installTime, Output(false), InstallFailed: true);
        }

        // Installs that ran side by side: the tail reports the test command only.
        if (pooled && steps.Count > 1)
        {
            lock (tail)
                tail.Clear();
        }

        if (DotnetPlan(command, workdir, pooled) is { } dotnet)
        {
            if (dotnet.RestoreCommands.Count > 0
                && !(pooled && DotnetVerify.IsRestoreUpToDate(workdir, dotnet.RestoreCommands, ArtifactsFor(workdir, pooled))))
            {
                if (pooled)
                    DotnetVerify.ClearRestoreStamp(workdir);
                foreach (var restore in dotnet.RestoreCommands)
                {
                    var restored = await RunAsync(restore, workdir).ConfigureAwait(false);
                    installTime += restored.Duration;
                    if (restored.TimedOut || restored.Cancelled || restored.ExitCode != 0)
                    {
                        Keep($"Dependency install failed: `{restore}`; the tests did not run.");
                        return new VerificationResult(false, restored.ExitCode, restored.TimedOut, restored.Cancelled, installTime, Output(false), InstallFailed: true);
                    }
                }
                if (pooled)
                    DotnetVerify.WriteRestoreStamp(workdir, dotnet.RestoreCommands);
                lock (tail)
                    tail.Clear();
            }
            command = dotnet.Command;
        }

        if (installOnly)
            return new VerificationResult(true, 0, false, false, installTime, Output(true));

        if (PreVerify is not null)
        {
            var (ok, hookTail) = await PreVerify(repo, workdir, cancellationToken).ConfigureAwait(false);
            if (!ok)
            {
                foreach (var line in hookTail)
                    await onOutput(new OutputLine(OutputStream.StdErr, line)).ConfigureAwait(false);
                return new VerificationResult(false, 1, false, false, installTime, hookTail);
            }
        }

        var result = await RunAsync(command, workdir).ConfigureAwait(false);

        var passed = !result.TimedOut && !result.Cancelled && result.ExitCode == 0;
        var verification = new VerificationResult(passed, result.ExitCode, result.TimedOut, result.Cancelled, installTime + result.Duration, Output(passed));
        if (afterRun is not null)
        {
            try
            {
                await afterRun(workdir, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await onOutput(new OutputLine(OutputStream.StdErr, $"The step after the command failed: {ex.Message}")).ConfigureAwait(false);
            }
        }
        return verification;
    }

    /// <summary>The slots of one repository: at most <c>max</c> at once, or as many as asked when <c>max</c> is 0.</summary>
    private sealed class SlotSet(int max)
    {
        private readonly object _lock = new();
        private readonly List<bool> _busy = [];
        private readonly SemaphoreSlim? _available = max > 0 ? new SemaphoreSlim(max, max) : null;

        public async Task<int> AcquireAsync(CancellationToken ct)
        {
            if (_available is not null)
                await _available.WaitAsync(ct).ConfigureAwait(false);
            lock (_lock)
            {
                var free = _busy.IndexOf(false);
                if (free >= 0)
                {
                    _busy[free] = true;
                    return free;
                }
                _busy.Add(true);
                return _busy.Count - 1;
            }
        }

        /// <summary>A free slot right now, or null when every one is busy (never waits).</summary>
        public int? TryAcquire()
        {
            if (_available is not null && !_available.Wait(0))
                return null;
            lock (_lock)
            {
                var free = _busy.IndexOf(false);
                if (free >= 0)
                {
                    _busy[free] = true;
                    return free;
                }
                _busy.Add(true);
                return _busy.Count - 1;
            }
        }

        public void Release(int slot)
        {
            lock (_lock)
                _busy[slot] = false;
            _available?.Release();
        }
    }
}
