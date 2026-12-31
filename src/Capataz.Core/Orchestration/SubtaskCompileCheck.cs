using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Tasks;
using Capataz.Core.Verification;

namespace Capataz.Core.Orchestration;

/// <summary>
/// The compile check a worker asks for while it edits (<c>capataz_check_compile</c>): its worktree as it is now goes into a
/// throwaway commit, and that is what compiles, elsewhere.
/// </summary>
public sealed class SubtaskCompileCheck(
    IEventStore store, WorktreeManager worktrees, GitClient git, Verifier verifier, DataPaths paths)
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(5);

    /// <summary>Null when no worker of that subtask is running.</summary>
    public async Task<CompileCheckResult?> RunAsync(string jobId, string subtaskId, CancellationToken ct)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        var taskId = events.LastOrDefault(e => e.Type == EventTypes.TaskCreated && e.SubtaskId == subtaskId)?.TaskId;
        if (taskId is null || TaskProjection.Fold(events.Where(e => e.TaskId == taskId).ToList()) is not { IsTerminal: false } state)
            return null;
        var worktree = paths.TaskWorktree(taskId);
        if (!Directory.Exists(worktree))
            return null;
        return await CheckAsync(git, worktrees, verifier, paths, state, worktree, ct).ConfigureAwait(false);
    }

    /// <summary>The same check for a worker whose tools run inside Capataz.</summary>
    internal static async Task<CompileCheckResult> CheckAsync(
        GitClient git, WorktreeManager worktrees, Verifier verifier, DataPaths paths, TaskState state, string worktree, CancellationToken ct)
    {
        var commit = await WorkingSnapshot.CreateAsync(git, worktree, ct).ConfigureAwait(false);
        var changed = await worktrees.ChangedFilesAsync(state.RepoPath, state.BaseCommit, commit, ct).ConfigureAwait(false);
        // Only what changed: the command of the job may build far more than the worker needs to know now.
        var command = FastCompileCheck.CommandFor(worktree, changed)
            ?? (state.CheckCommand is { Length: > 0 } check && check != FastCompileCheck.FromChanges ? check : null);
        return await FastCompileCheck.RunAsync(verifier, state.RepoPath, commit, worktree,
            paths.VerifyWorktree(Guid.NewGuid().ToString("n")), changed, command, Limit, ct).ConfigureAwait(false);
    }
}
