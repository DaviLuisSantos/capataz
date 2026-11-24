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
    ILogger<TaskOrchestrator> logger)
{
    public async Task RunAsync(string taskId, CancellationToken cancellationToken, CancellationToken shutdownToken)
    {
        var state = TaskProjection.Fold(await store.ReadAsync(taskId, 0, CancellationToken.None).ConfigureAwait(false));
        if (state is null || state.IsTerminal)
            return;

        var worktreePath = paths.TaskWorktree(taskId);
        var branch = TaskProjection.BranchName(taskId);
        var timeout = TimeSpan.FromSeconds(state.TimeoutSeconds);
        var worktreeCreated = false;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var worker = workers.Find(state.Worker);
            if (worker is null)
            {
                await FailAsync(taskId, $"Unknown worker '{state.Worker}'.").ConfigureAwait(false);
                return;
            }

            await worktrees.CreateBranchWorktreeAsync(state.RepoPath, worktreePath, branch, state.BaseCommit, cancellationToken).ConfigureAwait(false);
            worktreeCreated = true;
            await AppendAsync(taskId, EventTypes.WorktreeCreated, new WorktreeCreated(worktreePath, branch, state.BaseCommit)).ConfigureAwait(false);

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
                        PublishOutput(taskId, EventTypes.WorkerOutput, line);
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            await AppendAsync(taskId, EventTypes.WorkerFinished, new WorkerFinished(
                result.ExitCode,
                result.Tokens,
                (long)result.Duration.TotalMilliseconds,
                result.TimedOut,
                result.Cancelled,
                result.FinalMessage)).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            if (result.TimedOut)
            {
                await FailAsync(taskId, $"Worker timed out after {state.TimeoutSeconds}s; process tree killed.").ConfigureAwait(false);
                return;
            }

            var commit = await worktrees.CommitAllAsync(worktreePath, CommitMessage(taskId, state.Prompt), cancellationToken).ConfigureAwait(false);
            if (commit is null)
            {
                var reason = result.ExitCode == 0
                    ? "Worker finished without changing any file."
                    : $"Worker exited with code {result.ExitCode} without changing any file.";
                await FailAsync(taskId, reason).ConfigureAwait(false);
                return;
            }
            await AppendAsync(taskId, EventTypes.ChangesCommitted, new ChangesCommitted(commit.Commit, commit.Files)).ConfigureAwait(false);

            await AppendAsync(taskId, EventTypes.VerifyStarted, new VerifyStarted(state.TestCommand, commit.Commit)).ConfigureAwait(false);
            var verification = await verifier.VerifyAsync(
                state.RepoPath,
                commit.Commit,
                paths.VerifyWorktree(taskId),
                state.TestCommand,
                timeout,
                line =>
                {
                    PublishOutput(taskId, EventTypes.VerifyOutput, line);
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
            await AppendAsync(taskId, EventTypes.TaskCompleted, new TaskCompleted(verification.Passed)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (shutdownToken.IsCancellationRequested)
                await FailAsync(taskId, "interrupted (server shutting down)").ConfigureAwait(false);
            else
                await AppendAsync(taskId, EventTypes.TaskCancelled, new TaskCancelled("Cancelled by request.")).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Task {TaskId} failed", taskId);
            await FailAsync(taskId, $"Unexpected error: {ex.Message}").ConfigureAwait(false);
        }
        finally
        {
            if (worktreeCreated || Directory.Exists(worktreePath))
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
        }
    }

    private Task AppendAsync<T>(string taskId, string type, T payload) =>
        store.AppendAsync(taskId, type, payload, CancellationToken.None);

    private Task FailAsync(string taskId, string reason) =>
        AppendAsync(taskId, EventTypes.TaskFailed, new TaskFailed(reason));

    private void PublishOutput(string taskId, string type, OutputLine line) =>
        hub.Publish(StreamEvent.Transient(taskId, type, time.GetUtcNow(), new
        {
            stream = line.Stream == OutputStream.StdOut ? "stdout" : "stderr",
            line = line.Text,
        }));

    private static string CommitMessage(string taskId, string prompt)
    {
        var firstLine = prompt.Split('\n', 2)[0].Trim();
        if (firstLine.Length > 60)
            firstLine = firstLine[..60] + "…";
        return $"capataz: {firstLine}\n\nTask {taskId}\n\n{prompt.Trim()}\n";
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
