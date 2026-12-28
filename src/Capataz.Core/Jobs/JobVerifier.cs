using Capataz.Core.Artifacts;
using Capataz.Core.Config;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Kinds;
using Capataz.Core.Persistence;
using Capataz.Core.Verification;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Runs the job's test command against the integration commit, in a clean worktree, with a timeout.</summary>
public sealed class JobVerifier(Verifier verifier, WorktreeManager worktrees, IEventStore store, IOptions<CapatazOptions> options, DataPaths paths,
    IKindRegistry? kinds, ArtifactCollector? collector)
{
    private static readonly string[] DocsExtensions = [".md", ".markdown", ".txt", ".rst", ".adoc"];

    /// <summary>A verifier that collects no artifacts.</summary>
    public JobVerifier(Verifier verifier, WorktreeManager worktrees, IEventStore store, IOptions<CapatazOptions> options, DataPaths paths)
        : this(verifier, worktrees, store, options, paths, null, null)
    {
    }

    /// <summary>
    /// What stores the job's outputs from the verify worktree after the command; null when the job's kind declares none,
    /// or when they are in the commit and a stage keeps them, and the verification then runs without any extra step.
    /// </summary>
    public async Task<Func<string, CancellationToken, Task>?> CollectionAsync(string jobId, string repoPath, CancellationToken ct)
    {
        if (kinds is null || collector is null)
            return null;

        var created = (await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false))
            .FirstOrDefault(e => e.Type == JobEventTypes.JobCreated);
        var kind = JobKinds.Normalize(created?.GetPayload<JobCreated>().Kind);
        if (JobKinds.CommitsOutputs(kind))
            return null;
        var outputs = kinds.Resolve(kind, RepoConfig.Load(repoPath)).Outputs;
        return outputs.Count == 0
            ? null
            : (worktree, token) => collector.CollectAsync(jobId, worktree, outputs, null, "verify", token);
    }

    /// <summary>
    /// Returns true when <paramref name="changedFiles"/> is non-empty and every path (normalized to forward slashes)
    /// is a documentation/plain-text file.
    /// </summary>
    public static bool IsDocsOnlyChange(IReadOnlyList<string> changedFiles)
    {
        if (changedFiles is null || changedFiles.Count == 0)
            return false;

        foreach (var file in changedFiles)
        {
            var normalized = file.Replace('\\', '/');
            if (!DocsExtensions.Any(ext => normalized.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Returns true when <paramref name="changedFiles"/> is non-empty and every path (normalized to forward slashes)
    /// starts with "src/Capataz.Web/".
    /// </summary>
    public static bool IsWebOnlyChange(IReadOnlyList<string> changedFiles)
    {
        if (changedFiles is null || changedFiles.Count == 0)
            return false;

        foreach (var file in changedFiles)
        {
            var normalized = file.Replace('\\', '/');
            if (!normalized.StartsWith("src/Capataz.Web/", StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <param name="overlay">Existing tests to bring back from the base before the command runs (see <see cref="TestGuard"/>).</param>
    /// <param name="baseCommit">Optional base commit to compute the diff and enable the docs-only, web-only and focused optimizations.</param>
    public async Task<VerificationResult> VerifyAsync(
        string jobId, string repoPath, string commit, string testCommand, CancellationToken ct, TestOverlay? overlay = null, string? baseCommit = null)
        => (await VerifyWithCommandAsync(jobId, repoPath, commit, testCommand, ct, overlay, baseCommit).ConfigureAwait(false)).Result;

    /// <summary>
    /// Same as <see cref="VerifyAsync"/>, also returning the command that was actually run (the focused command when the diff
    /// narrowed it) so a caller can hand the same command to a repair.
    /// </summary>
    public async Task<(VerificationResult Result, string EffectiveCommand)> VerifyWithCommandAsync(
        string jobId, string repoPath, string commit, string testCommand, CancellationToken ct, TestOverlay? overlay = null, string? baseCommit = null)
    {
        var (effectiveCommand, narrowed, docsOnly) = await ResolveCommandAsync(repoPath, commit, testCommand, baseCommit, overlay, ct).ConfigureAwait(false);

        var scope = new EventScope(jobId, null);
        var startedCommand = narrowed ?? effectiveCommand;
        await store.AppendAsync(jobId, JobEventTypes.JobVerifyStarted, new JobVerifyStarted(startedCommand, commit), scope, CancellationToken.None)
            .ConfigureAwait(false);

        if (docsOnly)
        {
            string[] docsTail = ["Skipped test command: docs-only change."];
            await store.AppendAsync(jobId, JobEventTypes.JobVerifyFinished,
                new JobVerifyFinished(true, 0, false, docsTail), scope, CancellationToken.None)
                .ConfigureAwait(false);
            return (new VerificationResult(true, 0, false, false, TimeSpan.Zero, docsTail), effectiveCommand);
        }

        Func<string, CancellationToken, Task>? afterRun = null;
        string? notCollected = null;
        try
        {
            afterRun = await CollectionAsync(jobId, repoPath, ct).ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            // A broken .capataz.json leaves the artifacts out; it does not decide the verification.
            notCollected = $"Artifacts not collected: {ex.Message}";
        }

        var verifyPath = paths.VerifyWorktree($"job-{jobId[^Math.Min(8, jobId.Length)..]}");
        var (result, effective) = await RunFocusedAsync(repoPath, commit, verifyPath, effectiveCommand, narrowed, overlay, ct, afterRun: afterRun)
            .ConfigureAwait(false);
        if (notCollected is not null)
            result = result with { OutputTail = [.. result.OutputTail, notCollected] };

        await store.AppendAsync(jobId, JobEventTypes.JobVerifyFinished,
            new JobVerifyFinished(result.Passed, result.ExitCode, result.TimedOut, result.OutputTail), scope, CancellationToken.None)
            .ConfigureAwait(false);
        return (result, effective);
    }

    /// <summary>
    /// Resolves the command to run and the focused (narrowed) command for the diff: replaces dotnet test for web-only
    /// changes, flags docs-only changes, and narrows to the changed (plus restored overlay) files when FocusedIntegration is on.
    /// </summary>
    private async Task<(string EffectiveCommand, string? Narrowed, bool DocsOnly)> ResolveCommandAsync(
        string repoPath, string commit, string testCommand, string? baseCommit, TestOverlay? overlay, CancellationToken ct)
    {
        var effectiveCommand = testCommand;
        var docsOnly = false;
        var focused = options.Value.FocusedIntegration;
        IReadOnlyList<string> changedFiles = [];
        if (!string.IsNullOrWhiteSpace(baseCommit) && (IsDotnetTestCommand(testCommand) || focused))
            changedFiles = await worktrees.ChangedFilesAsync(repoPath, baseCommit, commit, ct).ConfigureAwait(false);

        if (IsDotnetTestCommand(testCommand))
        {
            if (IsDocsOnlyChange(changedFiles))
                docsOnly = true;
            else if (IsWebOnlyChange(changedFiles) && File.Exists(Path.Combine(repoPath, "src", "Capataz.Web", "package.json")))
                effectiveCommand = "npm --prefix src/Capataz.Web run build";
        }

        string? narrowed = null;
        if (focused && !docsOnly && changedFiles.Count > 0)
        {
            var impactFiles = changedFiles
                .Concat(overlay?.RestorePaths ?? Array.Empty<string>())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            narrowed = TestImpact.Narrow(effectiveCommand, impactFiles);
        }
        return (effectiveCommand, narrowed, docsOnly);
    }

    /// <summary>
    /// Runs the command in the verify worktree, narrowing to <paramref name="narrowed"/> when present. A narrowed run that
    /// passes without showing a test ran falls back to the full command or reports a clean compile, per options;
    /// with <paramref name="alwaysFallBack"/> it always runs the full command.
    /// </summary>
    private async Task<(VerificationResult Result, string EffectiveCommand)> RunFocusedAsync(
        string repoPath, string commit, string verifyPath, string effectiveCommand, string? narrowed, TestOverlay? overlay, CancellationToken ct,
        bool alwaysFallBack = false, Func<string, CancellationToken, Task>? afterRun = null)
    {
        var repair = options.Value.Repair;
        var commandToRun = narrowed ?? effectiveCommand;
        var testsRan = false;
        var result = await verifier.VerifyAsync(
            repoPath, commit, verifyPath, commandToRun,
            TimeSpan.FromSeconds(repair.JobVerifyTimeoutSeconds),
            line =>
            {
                if (narrowed is not null && !testsRan && TestImpact.ShowsTestsRan(line.Text))
                    testsRan = true;
                return ValueTask.CompletedTask;
            },
            ct, overlay, afterRun).ConfigureAwait(false);

        var effective = commandToRun;
        string? note = null;
        if (narrowed is not null && result.Passed && !testsRan)
        {
            if (alwaysFallBack || options.Value.FocusedIntegrationFallbackToFull)
            {
                result = await verifier.VerifyAsync(
                    repoPath, commit, verifyPath, effectiveCommand,
                    TimeSpan.FromSeconds(repair.JobVerifyTimeoutSeconds),
                    _ => ValueTask.CompletedTask,
                    ct, overlay, afterRun).ConfigureAwait(false);
                effective = effectiveCommand;
            }
            else
            {
                note = "Focused integration: compiled cleanly (0 matching tests for diff).";
            }
        }

        var tail = repair.OutputTailLines > 0 ? result.OutputTail.TakeLast(repair.OutputTailLines).ToArray() : [];
        if (note is not null)
            tail = [.. tail, note];
        return (result with { OutputTail = tail }, effective);
    }

    /// <summary>
    /// True when <paramref name="command"/> is a single <c>dotnet build</c> or <c>dotnet test</c>, which documentation does
    /// not affect. A command with anything chained to it is not: the rest may check the documentation itself.
    /// </summary>
    public static bool IsPlainDotnetCommand(string command)
    {
        var trimmed = command.Trim();
        return ((trimmed + " ").StartsWith("dotnet build ", StringComparison.OrdinalIgnoreCase)
                || (trimmed + " ").StartsWith("dotnet test ", StringComparison.OrdinalIgnoreCase))
            && trimmed.IndexOfAny(['&', '|', ';', '\n', '`', '$', '>', '<']) < 0;
    }

    private static bool IsDotnetTestCommand(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return false;
        // Match "dotnet test" as a command (not part of another word)
        var trimmed = command.Trim();
        return trimmed.StartsWith("dotnet test", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains(" dotnet test", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gets a verification slot ready for <paramref name="commit"/> ahead of the real run (see
    /// <see cref="Verifier.PrewarmAsync"/>). Writes no event; best effort.
    /// </summary>
    public Task PrewarmAsync(string jobId, string repoPath, string commit, string? command, CancellationToken ct) =>
        verifier.PrewarmAsync(repoPath, commit, paths.VerifyWorktree($"job-{jobId[^Math.Min(8, jobId.Length)..]}"), command, ct);

    /// <summary>
    /// Records a verification already made of <paramref name="commit"/> with the same command (by the repair engine or
    /// the race arbiter) without running it again: job.verify.started and job.verify.finished with <c>Reused</c>.
    /// A caller whose commit needs a <see cref="TestOverlay"/> must not reuse a run made without it: it verifies again.
    /// </summary>
    public Task<VerificationResult> ReuseAsync(string jobId, string commit, string testCommand, VerificationResult verified) =>
        ReuseAsync(jobId, commit, testCommand, verified, afterRun: null);

    /// <summary>
    /// Same as <see cref="ReuseAsync(string, string, string, VerificationResult)"/>, optionally invoking
    /// <paramref name="afterRun"/> (for example to collect artifacts) before recording <c>job.verify.finished</c>.
    /// </summary>
    public async Task<VerificationResult> ReuseAsync(
        string jobId,
        string commit,
        string testCommand,
        VerificationResult verified,
        Func<string, CancellationToken, Task>? afterRun,
        string? worktreePath = null,
        CancellationToken ct = default)
    {
        var repair = options.Value.Repair;
        var scope = new EventScope(jobId, null);
        await store.AppendAsync(jobId, JobEventTypes.JobVerifyStarted, new JobVerifyStarted(testCommand, commit), scope, CancellationToken.None)
            .ConfigureAwait(false);

        var tail = repair.OutputTailLines > 0 ? verified.OutputTail.TakeLast(repair.OutputTailLines).ToArray() : [];
        if (afterRun is not null)
        {
            try
            {
                await afterRun(worktreePath ?? "", ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                tail = [.. tail, $"Artifacts not collected: {ex.Message}"];
            }
        }

        await store.AppendAsync(jobId, JobEventTypes.JobVerifyFinished,
            new JobVerifyFinished(verified.Passed, verified.ExitCode, verified.TimedOut, tail, Reused: true), scope, CancellationToken.None)
            .ConfigureAwait(false);
        return verified with { OutputTail = tail };
    }

    /// <summary>
    /// True when the dependency install (or .NET restore) that <paramref name="command"/> needs also fails at
    /// <paramref name="commit"/> (the job's base): the failure is not the diff's. Runs only the install, in the worktree
    /// <c>job-{id8}-base</c> (a pool slot with the warm pool); writes no event. Called only after an install failed.
    /// </summary>
    public async Task<bool> InstallFailsAtAsync(string jobId, string repoPath, string commit, string command, CancellationToken ct)
    {
        var verifyPath = paths.VerifyWorktree($"job-{jobId[^Math.Min(8, jobId.Length)..]}-base");
        var result = await verifier.InstallAsync(
            repoPath, commit, verifyPath, command, TimeSpan.FromSeconds(options.Value.Repair.JobVerifyTimeoutSeconds), ct).ConfigureAwait(false);
        return result is { Passed: false, InstallFailed: true, Cancelled: false };
    }

    /// <summary>
    /// True when every test <paramref name="failureOutput"/> reports as failed also fails at <paramref name="commit"/> (the
    /// job's base): the failure is not the diff's. Runs only those tests, in the worktree <c>job-{id8}-base-tests</c>; writes
    /// no event. False whenever that cannot be told (names unread or incomplete, command that cannot be narrowed, a base run
    /// that passes, does not install, times out or does not build).
    /// </summary>
    public async Task<bool> TestsFailAtAsync(
        string jobId, string repoPath, string commit, string command, IReadOnlyList<string> failureOutput, CancellationToken ct)
    {
        if (TestImpact.FailedTestNames(command, failureOutput) is not { Complete: true, Names.Count: > 0 } failed)
            return false;

        // A command that already has a filter is not narrowed again: it runs as it is.
        var baseCommand = TestImpact.NarrowToFailedTests(command, failureOutput)
            ?? (command.Contains("--filter", StringComparison.OrdinalIgnoreCase) ? command : null);
        if (baseCommand is null)
            return false;

        var result = await VerifyQuietAsync(jobId, repoPath, commit, baseCommand, "base-tests", ct).ConfigureAwait(false);
        if (result.Passed || result.InstallFailed || result.TimedOut || result.Cancelled)
            return false;

        var atBase = TestImpact.FailedTestNames(baseCommand, result.OutputTail);
        return atBase is not null && failed.Names.All(name => atBase.Names.Contains(name, StringComparer.Ordinal));
    }

    /// <summary>Same as <see cref="VerifyAsync"/>, in the worktree <c>job-{id8}-{slot}</c>, writing no event.</summary>
    /// <param name="baseCommit">Optional base commit to compute the diff and enable the docs-only, web-only and focused optimizations.</param>
    /// <param name="focusFiles">
    /// Optional test files the run is about: with FocusedIntegration on, the command is narrowed to them (the docs-only and
    /// web-only rules do not apply), and a narrowed pass that shows no test ran always runs the complete command.
    /// </param>
    /// <param name="afterRun">Optional callback invoked with the worktree path after the command runs and before cleanup.</param>
    public async Task<VerificationResult> VerifyQuietAsync(
        string jobId, string repoPath, string commit, string command, string slot, CancellationToken ct, TestOverlay? overlay = null,
        string? baseCommit = null, IReadOnlyList<string>? focusFiles = null, Func<string, CancellationToken, Task>? afterRun = null)
        => (await VerifyQuietWithCommandAsync(jobId, repoPath, commit, command, slot, ct, overlay, baseCommit, focusFiles, afterRun).ConfigureAwait(false)).Result;

    /// <summary>
    /// Same as <see cref="VerifyQuietAsync"/>, also returning the command job.verify.started reports for the run, so the
    /// caller can write the pair with <see cref="AppendVerificationAsync"/> later.
    /// </summary>
    public async Task<(VerificationResult Result, string StartedCommand)> VerifyQuietWithCommandAsync(
        string jobId, string repoPath, string commit, string command, string slot, CancellationToken ct, TestOverlay? overlay = null,
        string? baseCommit = null, IReadOnlyList<string>? focusFiles = null, Func<string, CancellationToken, Task>? afterRun = null)
    {
        var focusing = focusFiles is { Count: > 0 } && options.Value.FocusedIntegration;
        var (effectiveCommand, narrowed, docsOnly) = focusing
            ? (command, TestImpact.Narrow(command, focusFiles!), false)
            : await ResolveCommandAsync(repoPath, commit, command, baseCommit, overlay, ct).ConfigureAwait(false);
        var startedCommand = narrowed ?? effectiveCommand;
        if (docsOnly)
            return (new VerificationResult(true, 0, false, false, TimeSpan.Zero, ["Skipped test command: docs-only change."]), startedCommand);

        var verifyPath = paths.VerifyWorktree($"job-{jobId[^Math.Min(8, jobId.Length)..]}-{slot}");
        var (result, _) = await RunFocusedAsync(repoPath, commit, verifyPath, effectiveCommand, narrowed, overlay, ct, alwaysFallBack: focusing, afterRun: afterRun)
            .ConfigureAwait(false);
        return (result, startedCommand);
    }

    /// <summary>Writes job.verify.started and job.verify.finished for a run made without events (<see cref="VerifyQuietWithCommandAsync"/>).</summary>
    public async Task AppendVerificationAsync(string jobId, string commit, string startedCommand, VerificationResult result)
    {
        var scope = new EventScope(jobId, null);
        await store.AppendAsync(jobId, JobEventTypes.JobVerifyStarted, new JobVerifyStarted(startedCommand, commit), scope, CancellationToken.None)
            .ConfigureAwait(false);
        await store.AppendAsync(jobId, JobEventTypes.JobVerifyFinished,
            new JobVerifyFinished(result.Passed, result.ExitCode, result.TimedOut, result.OutputTail), scope, CancellationToken.None)
            .ConfigureAwait(false);
    }
}
