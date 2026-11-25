using System.Text;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Streaming;
using Capataz.Core.Tasks;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Orchestration;

/// <summary>
/// Runs one task end to end: worktree → worker (edits only) → commit → verify in a clean worktree → cleanup.
/// Every step is recorded as a durable event.
/// </summary>
public sealed class TaskOrchestrator(
    IEventStore store,
    TaskEventHub hub,
    WorkerRegistry workers,
    WorktreeManager worktrees,
    Verifier verifier,
    DataPaths paths,
    TimeProvider time,
    ILogger<TaskOrchestrator> logger,
    DependencySync? dependencySync = null)
{
    public async Task RunAsync(string taskId, CancellationToken cancellationToken, CancellationToken shutdownToken)
    {
        var state = TaskProjection.Fold(await store.ReadAsync(taskId, 0, CancellationToken.None).ConfigureAwait(false));
        if (state is null || state.IsTerminal)
            return;

        var worktreePath = paths.TaskWorktree(taskId);
        Terminal terminal;
        try
        {
            terminal = await ExecuteAsync(state, worktreePath, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            terminal = shutdownToken.IsCancellationRequested
                ? Failed("interrupted (server shutting down)")
                : new Terminal(EventTypes.TaskCancelled, new TaskCancelled("Cancelled by request."));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Task {TaskId} failed", taskId);
            terminal = Failed($"Unexpected error: {ex.Message}");
        }

        // Clean up before the terminal event, so "finished" always means "worktree removed".
        if (Directory.Exists(worktreePath))
        {
            try
            {
                // The branch is kept; only the working copy goes away.
                await worktrees.RemoveWorktreeAsync(state.RepoPath, worktreePath, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not remove worktree {Path}", worktreePath);
            }
        }

        await AppendAsync(taskId, terminal.Type, terminal.Payload).ConfigureAwait(false);
    }

    private sealed record Terminal(string Type, object Payload);

    private static Terminal Failed(string reason) => new(EventTypes.TaskFailed, new TaskFailed(reason));

    private async Task<Terminal> ExecuteAsync(TaskState state, string worktreePath, CancellationToken cancellationToken)
    {
        var taskId = state.Id;
        var branch = state.Branch;
        var timeout = TimeSpan.FromSeconds(state.TimeoutSeconds);

        cancellationToken.ThrowIfCancellationRequested();
        var worker = workers.Find(state.Worker);
        if (worker is null)
            return Failed($"Unknown worker '{state.Worker}'.");

        await worktrees.CreateBranchWorktreeAsync(state.RepoPath, worktreePath, branch, state.BaseCommit, cancellationToken).ConfigureAwait(false);

        string? headCommit = null;
        IReadOnlyList<string>? mergedBranches = null;
        if (state.MergeBranches.Count > 0)
        {
            var merge = await worktrees.MergeAsync(worktreePath, state.MergeBranches, cancellationToken).ConfigureAwait(false);
            if (!merge.Succeeded)
                return Failed($"merge conflict with {merge.ConflictBranch}: {string.Join(", ", merge.ConflictFiles)}");
            headCommit = merge.HeadCommit;
            mergedBranches = state.MergeBranches;
        }
        await AppendAsync(taskId, EventTypes.WorktreeCreated,
            new WorktreeCreated(worktreePath, branch, state.BaseCommit, headCommit, mergedBranches)).ConfigureAwait(false);

        await AppendAsync(taskId, EventTypes.WorkerStarted, new WorkerStarted(worker.Name)).ConfigureAwait(false);
        WorkerResult result;
        await using (var log = new WorkerLog(paths.WorkerLog(taskId), paths.WorkerStderrLog(taskId)))
        {
            result = await worker.RunAsync(
                worktreePath,
                state.Prompt,
                timeout,
                async line =>
                {
                    await log.WriteAsync(line).ConfigureAwait(false);
                    PublishOutput(state, EventTypes.WorkerOutput, line);
                },
                cancellationToken).ConfigureAwait(false);
        }

        await AppendAsync(taskId, EventTypes.WorkerFinished, new WorkerFinished(
            result.ExitCode,
            result.Tokens,
            (long)result.Duration.TotalMilliseconds,
            result.TimedOut,
            result.Cancelled,
            result.FinalMessage,
            result.EstimatedCostUsd,
            result.StepLimitHit)).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        if (result.TimedOut)
            return Failed($"Worker timed out after {state.TimeoutSeconds}s; process tree killed.");

        var commit = await worktrees.CommitAllAsync(worktreePath, CommitMessage(taskId, state.Title, state.Prompt), cancellationToken).ConfigureAwait(false);
        if (commit is not null && dependencySync is not null)
        {
            // The worker cannot run the package manager; regenerate lockfiles for changed manifests before verifying.
            var sync = await dependencySync.SyncAndCommitAsync(
                worktreePath, commit, line => { PublishOutput(state, EventTypes.WorkerOutput, line); return ValueTask.CompletedTask; },
                cancellationToken).ConfigureAwait(false);
            foreach (var run in sync.Runs)
            {
                await AppendAsync(taskId, EventTypes.DependenciesSynced, new DependenciesSynced(
                    run.Directory, run.Command, run.Succeeded, run.ExitCode, run.TimedOut, run.DurationMs, run.OutputTail)).ConfigureAwait(false);
            }
            commit = sync.Commit;
        }
        if (result.StepLimitHit)
        {
            // Keep the partial work on the branch so a repair can continue from it.
            if (commit is not null)
                await AppendAsync(taskId, EventTypes.ChangesCommitted, new ChangesCommitted(commit.Commit, commit.Files)).ConfigureAwait(false);
            return Failed($"{WorkerFailures.MaxSteps}: {result.FinalMessage ?? "step limit reached"}");
        }

        if (commit is null)
        {
            return Failed(result.ExitCode == 0
                ? "Worker finished without changing any file."
                : $"Worker exited with code {result.ExitCode} without changing any file.");
        }
        await AppendAsync(taskId, EventTypes.ChangesCommitted, new ChangesCommitted(commit.Commit, commit.Files)).ConfigureAwait(false);

        // No command: nothing to verify; the task is approved without verification.
        if (string.IsNullOrWhiteSpace(state.TestCommand))
            return new Terminal(EventTypes.TaskCompleted, new TaskCompleted(true, false));

        await AppendAsync(taskId, EventTypes.VerifyStarted, new VerifyStarted(state.TestCommand, commit.Commit)).ConfigureAwait(false);
        var verification = await verifier.VerifyAsync(
            state.RepoPath,
            commit.Commit,
            paths.VerifyWorktree(taskId),
            state.TestCommand,
            timeout,
            line =>
            {
                PublishOutput(state, EventTypes.VerifyOutput, line);
                return ValueTask.CompletedTask;
            },
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        await AppendAsync(taskId, EventTypes.VerifyFinished, new VerifyFinished(
            verification.Passed,
            verification.ExitCode,
            verification.TimedOut,
            (long)verification.Duration.TotalMilliseconds,
            verification.OutputTail)).ConfigureAwait(false);
        return new Terminal(EventTypes.TaskCompleted, new TaskCompleted(verification.Passed));
    }
    private Task AppendAsync<T>(string taskId, string type, T payload) =>
        store.AppendAsync(taskId, type, payload, CancellationToken.None);

    private Task FailAsync(string taskId, string reason) =>
        AppendAsync(taskId, EventTypes.TaskFailed, new TaskFailed(reason));

    private void PublishOutput(TaskState state, string type, OutputLine line) =>
        hub.Publish(StreamEvent.Transient(state.Id, type, time.GetUtcNow(), new
        {
            stream = line.Stream == OutputStream.StdOut ? "stdout" : "stderr",
            line = line.Text,
        }, state.JobId, state.SubtaskId));

    /// <summary>The subject is the task's title (a subtask's title) when it has one, else the prompt's first line.</summary>
    internal static string CommitMessage(string taskId, string? title, string prompt)
    {
        var subject = (string.IsNullOrWhiteSpace(title) ? prompt : title).Split('\n', 2)[0].Trim();
        if (subject.Length > 60)
            subject = subject[..60] + "…";
        return $"capataz: {subject}\n\nTask {taskId}\n\n{prompt.Trim()}\n";
    }
}

/// <summary>Raw worker output goes to files, never to the database.</summary>
internal sealed class WorkerLog(string stdoutPath, string stderrPath) : IAsyncDisposable
{
    private StreamWriter? _stdout;
    private StreamWriter? _stderr;

    public async ValueTask WriteAsync(OutputLine line)
    {
        var writer = line.Stream == OutputStream.StdOut
            ? _stdout ??= Open(stdoutPath)
            : _stderr ??= Open(stderrPath);
        await writer.WriteLineAsync(line.Text).ConfigureAwait(false);
    }

    private static StreamWriter Open(string path) =>
        new(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

    public async ValueTask DisposeAsync()
    {
        if (_stdout is not null)
            await _stdout.DisposeAsync().ConfigureAwait(false);
        if (_stderr is not null)
            await _stderr.DisposeAsync().ConfigureAwait(false);
    }
}
