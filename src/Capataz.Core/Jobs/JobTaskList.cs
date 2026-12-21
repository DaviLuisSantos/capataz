using System.Text.Json;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Persistence;

namespace Capataz.Core.Jobs;

/// <summary>
/// Persisted task list for a job, stored at ~/.capataz/tasks/{jobId}/tasklist.json.
/// Provides atomic claim operations via file locking.
/// </summary>
public sealed class JobTaskList : IWorkerTaskList
{
    private readonly DataPaths _paths;
    private readonly IEventStore _store;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public JobTaskList(DataPaths paths, IEventStore store)
    {
        _paths = paths;
        _store = store;
    }

    private string TaskListPath(string jobId) =>
        Path.Combine(_paths.Root, "tasks", jobId, "tasklist.json");

    private async Task<TaskListData> LoadAsync(string jobId, CancellationToken ct)
    {
        var path = TaskListPath(jobId);
        if (!File.Exists(path))
        {
            // Initialize from job events if not exists
            return await InitializeFromEventsAsync(jobId, ct).ConfigureAwait(false);
        }

        try
        {
            var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            var data = JsonSerializer.Deserialize<TaskListData>(json, CapatazJson.Options);
            return data ?? new TaskListData(jobId, [], DateTimeOffset.UtcNow);
        }
        catch (JsonException)
        {
            // Corrupted file, reinitialize from events
            return await InitializeFromEventsAsync(jobId, ct).ConfigureAwait(false);
        }
    }

    private async Task<TaskListData> InitializeFromEventsAsync(string jobId, CancellationToken ct)
    {
        var planCreated = (await _store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false))
            .Where(e => e.Type == JobEventTypes.PlanCreated)
            .Select(e => e.GetPayload<PlanCreated>())
            .FirstOrDefault();

        if (planCreated?.Plan is not { } plan)
            return new TaskListData(jobId, [], DateTimeOffset.UtcNow);

        var subtasks = plan.Subtasks.Select(s => new SubtaskEntry
        {
            SubtaskId = s.Id,
            Title = s.Title,
            Worker = s.Worker,
            DependsOn = s.DependsOn.ToList(),
            Status = SubtaskExecutionStatus.Pending,
            ClaimedBy = null,
            ProgressNote = null,
            Outcome = null
        }).ToList();

        // Mark subtasks with no dependencies as Available
        foreach (var st in subtasks)
        {
            if (st.DependsOn.Count == 0)
                st.Status = SubtaskExecutionStatus.Available;
        }

        var data = new TaskListData(jobId, subtasks, DateTimeOffset.UtcNow);
        await SaveAsync(data, ct).ConfigureAwait(false);
        return data;
    }

    public async Task InitializeFromPlanAsync(string jobId, Plan plan, IReadOnlyCollection<string>? alreadySucceeded = null, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var succeededSet = new HashSet<string>(alreadySucceeded ?? []);
            var subtasks = plan.Subtasks.Select(s => new SubtaskEntry
            {
                SubtaskId = s.Id,
                Title = s.Title,
                Worker = s.Worker,
                DependsOn = s.DependsOn.ToList(),
                Status = succeededSet.Contains(s.Id) ? SubtaskExecutionStatus.Completed : SubtaskExecutionStatus.Pending,
                ClaimedBy = null,
                ProgressNote = succeededSet.Contains(s.Id) ? "Completed in previous run" : null,
                Outcome = succeededSet.Contains(s.Id) ? new SubtaskOutcome(s.Id, "", true, null, null) : null
            }).ToList();

            // First pass: mark subtasks with no dependencies as Available (unless already completed)
            foreach (var st in subtasks)
            {
                if (st.Status != SubtaskExecutionStatus.Completed && st.DependsOn.Count == 0)
                    st.Status = SubtaskExecutionStatus.Available;
            }

            // Second pass: for already-completed subtasks, unblock their dependents
            var completedIds = succeededSet;
            foreach (var dependent in subtasks.Where(s => s.Status == SubtaskExecutionStatus.Pending))
            {
                if (dependent.DependsOn.All(depId => completedIds.Contains(depId)))
                {
                    dependent.Status = SubtaskExecutionStatus.Available;
                }
            }

            var data = new TaskListData(jobId, subtasks, DateTimeOffset.UtcNow);
            await SaveAsync(data, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task SaveAsync(TaskListData data, CancellationToken ct)
    {
        var path = TaskListPath(data.JobId);
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);

        var tempPath = path + ".tmp";
        var json = JsonSerializer.Serialize(data, CapatazJson.Options);
        await File.WriteAllTextAsync(tempPath, json, ct).ConfigureAwait(false);
        File.Move(tempPath, path, overwrite: true);
    }

    public async Task<IReadOnlyList<SubtaskStatusInfo>> GetAvailableSubtasksAsync(string jobId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var data = await LoadAsync(jobId, ct).ConfigureAwait(false);
            return data.Subtasks
                .Where(s => s.Status == SubtaskExecutionStatus.Available)
                .Select(s => new SubtaskStatusInfo(
                    s.SubtaskId, s.Title, s.Worker, s.Status, s.DependsOn, s.ClaimedBy, s.ProgressNote))
                .ToList();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> ClaimSubtaskAsync(string jobId, string subtaskId, string workerName, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var data = await LoadAsync(jobId, ct).ConfigureAwait(false);
            var subtask = data.Subtasks.FirstOrDefault(s => s.SubtaskId == subtaskId);
            if (subtask is null || subtask.Status != SubtaskExecutionStatus.Available)
                return false;

            subtask.Status = SubtaskExecutionStatus.Claimed;
            subtask.ClaimedBy = workerName;
            subtask.ProgressNote = "Claimed by worker";
            data = data with { UpdatedAt = DateTimeOffset.UtcNow };

            await SaveAsync(data, ct).ConfigureAwait(false);

            // Emit event
            await _store.AppendAsync(jobId, JobEventTypes.SubtaskClaimed,
                new SubtaskClaimed(subtaskId, workerName),
                new EventScope(jobId, subtaskId), ct).ConfigureAwait(false);

            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UpdateProgressAsync(string jobId, string subtaskId, SubtaskExecutionStatus status, string? note = null, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var data = await LoadAsync(jobId, ct).ConfigureAwait(false);
            var subtask = data.Subtasks.FirstOrDefault(s => s.SubtaskId == subtaskId);
            if (subtask is null)
                return;

            subtask.Status = status;
            if (note is not null)
                subtask.ProgressNote = note;
            data = data with { UpdatedAt = DateTimeOffset.UtcNow };

            await SaveAsync(data, ct).ConfigureAwait(false);

            // Emit progress event
            await _store.AppendAsync(jobId, JobEventTypes.SubtaskProgress,
                new SubtaskProgress(subtaskId, status, note),
                new EventScope(jobId, subtaskId), ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task CompleteSubtaskAsync(string jobId, string subtaskId, SubtaskOutcome outcome, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var data = await LoadAsync(jobId, ct).ConfigureAwait(false);
            var subtask = data.Subtasks.FirstOrDefault(s => s.SubtaskId == subtaskId);
            if (subtask is null)
                return;

            subtask.Status = outcome.Succeeded ? SubtaskExecutionStatus.Completed : SubtaskExecutionStatus.Failed;
            subtask.Outcome = outcome;
            subtask.ProgressNote = outcome.Succeeded ? "Completed successfully" : $"Failed: {outcome.Reason}";
            data = data with { UpdatedAt = DateTimeOffset.UtcNow };

            // If completed, unblock dependent subtasks
            if (outcome.Succeeded)
            {
                foreach (var dependent in data.Subtasks.Where(s => s.DependsOn.Contains(subtaskId)))
                {
                    if (dependent.Status == SubtaskExecutionStatus.Pending &&
                        dependent.DependsOn.All(depId =>
                            data.Subtasks.First(d => d.SubtaskId == depId).Status == SubtaskExecutionStatus.Completed))
                    {
                        dependent.Status = SubtaskExecutionStatus.Available;
                    }
                }
            }

            await SaveAsync(data, ct).ConfigureAwait(false);

            // Emit completion event
            if (outcome.Succeeded)
            {
                await _store.AppendAsync<SubtaskCompleted>(jobId, JobEventTypes.SubtaskCompleted,
                    new SubtaskCompleted(subtaskId, outcome.TaskId, outcome.Commit, outcome.Report, outcome.ChangedFiles),
                    new EventScope(jobId, subtaskId), ct).ConfigureAwait(false);
            }
            else
            {
                await _store.AppendAsync<SubtaskFailed>(jobId, JobEventTypes.SubtaskFailed,
                    new SubtaskFailed(subtaskId, outcome.Reason ?? "Unknown error"),
                    new EventScope(jobId, subtaskId), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task ReleaseClaimAsync(string jobId, string subtaskId, string workerName, CancellationToken ct = default)
    {
        // Use a non-cancellable token for the lock and I/O since we're cleaning up during cancellation.
        // The original token may already be cancelled, so we use a fresh token with a timeout.
        using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        
        try
        {
            await _writeLock.WaitAsync(cleanupCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // If we can't get the lock within 30s, give up - the claim will be stale but that's acceptable
            return;
        }
        try
        {
            var data = await LoadAsync(jobId, cleanupCts.Token).ConfigureAwait(false);
            var subtask = data.Subtasks.FirstOrDefault(s => s.SubtaskId == subtaskId);
            if (subtask is null || subtask.ClaimedBy != workerName)
                return;

            subtask.Status = SubtaskExecutionStatus.Available;
            subtask.ClaimedBy = null;
            subtask.ProgressNote = "Released, available for claim";
            data = data with { UpdatedAt = DateTimeOffset.UtcNow };

            await SaveAsync(data, cleanupCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Timeout during load/save - give up
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<JobTaskListSnapshot> GetSnapshotAsync(string jobId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var data = await LoadAsync(jobId, ct).ConfigureAwait(false);
            return new JobTaskListSnapshot(
                jobId,
                data.Subtasks.Select(s => new SubtaskStatusInfo(
                    s.SubtaskId, s.Title, s.Worker, s.Status, s.DependsOn, s.ClaimedBy, s.ProgressNote)).ToList(),
                data.UpdatedAt);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private sealed record TaskListData(
        string JobId,
        List<SubtaskEntry> Subtasks,
        DateTimeOffset UpdatedAt);

    private sealed class SubtaskEntry
    {
        public string SubtaskId { get; init; } = "";
        public string Title { get; init; } = "";
        public string Worker { get; init; } = "";
        public List<string> DependsOn { get; init; } = [];
        public SubtaskExecutionStatus Status { get; set; } = SubtaskExecutionStatus.Pending;
        public string? ClaimedBy { get; set; }
        public string? ProgressNote { get; set; }
        public SubtaskOutcome? Outcome { get; set; }
    }
}
