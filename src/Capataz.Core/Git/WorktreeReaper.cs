using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Git;

/// <summary>
/// Removes a worktree folder in O(1): it is renamed into a <c>.trash</c> folder beside it and deleted later, one at a
/// time, in the background.
/// </summary>
public sealed class WorktreeReaper(ILogger<WorktreeReaper> logger, Func<string, Task>? delete = null)
{
    /// <summary>The folder, beside the discarded ones, that holds what still has to be deleted.</summary>
    public const string TrashFolder = ".trash";

    private readonly Func<string, Task> _delete = delete ?? WorktreeManager.DeleteDirectoryAsync;
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly object _gate = new();
    private Task? _consumer;
    private int _pending;
    private TaskCompletionSource? _drained;

    /// <summary>
    /// Renames <paramref name="path"/> out of the way and queues its deletion. False when it could not be renamed (on
    /// Windows, a process still holds something inside it): the folder stays where it was.
    /// </summary>
    public bool TryDiscard(string path)
    {
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (Path.GetDirectoryName(full) is not { Length: > 0 } parent)
                return false;
            var trash = Path.Combine(parent, TrashFolder);
            Directory.CreateDirectory(trash);
            var target = Path.Combine(trash, $"{Path.GetFileName(full)}-{Guid.NewGuid():N}");
            Directory.Move(full, target);
            Enqueue(target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not move {Path} to the trash", path);
            return false;
        }
    }

    /// <summary>Completes when everything queued so far (and meanwhile) has been deleted or given up on.</summary>
    public Task DrainAsync()
    {
        lock (_gate)
        {
            if (_pending == 0)
                return Task.CompletedTask;
            _drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _drained.Task;
        }
    }

    /// <summary>Queues what a previous run left in the <c>.trash</c> of <paramref name="worktreesDirectory"/>.</summary>
    public void SweepLeftovers(string worktreesDirectory)
    {
        var trash = Path.Combine(worktreesDirectory, TrashFolder);
        try
        {
            if (!Directory.Exists(trash))
                return;
            foreach (var leftover in Directory.GetDirectories(trash))
                Enqueue(leftover);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not sweep {Path}", trash);
        }
    }

    private void Enqueue(string path)
    {
        lock (_gate)
        {
            _pending++;
            _consumer ??= Task.Run(ConsumeAsync);
        }
        _queue.Writer.TryWrite(path);
    }

    private async Task ConsumeAsync()
    {
        await foreach (var path in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                if (Directory.Exists(path))
                    await _delete(path).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // What is left stays in the trash and is swept at the next startup.
                logger.LogWarning(ex, "Could not delete the discarded worktree {Path}", path);
            }

            lock (_gate)
            {
                if (--_pending == 0)
                {
                    _drained?.TrySetResult();
                    _drained = null;
                }
            }
        }
    }
}
