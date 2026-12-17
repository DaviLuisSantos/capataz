using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>
/// Live quota signals on the job paths that run a worker outside the task queue. Job subtasks run as ordinary tasks
/// through TaskOrchestrator, which already reads them; the scout and the direct answer stream their own output.
/// </summary>
public class QuotaSignalJobPathTests
{
    private const string RateLimitLine =
        """{"type":"system","subtype":"api_retry","error":"rate_limit","error_status":429,"retry_delay_ms":2500,"attempt":1}""";

    private sealed class RecordingHealth : IWorkerHealth
    {
        public List<(string Worker, QuotaFailureSignal Signal, string? Model)> Signals { get; } = [];

        public bool IsAvailable(string worker, string? model = null) => true;
        public WorkerHealthStatus GetStatus(string worker, string? model = null) => new(worker, true, 0, null, null);
        public bool TryAcquire(string worker, string? model = null) => true;
        public void RecordSuccess(string worker, string? model = null) { }
        public void RecordFailure(string worker, string reason, string? model = null) { }

        public void RecordQuotaSignal(string worker, QuotaFailureSignal signal, string? model = null)
        {
            lock (Signals) Signals.Add((worker, signal, model));
        }
    }

    /// <summary>Emits a rate-limit notice and records how many signals the health had seen before the run ended.</summary>
    private sealed class ThrottledWorker(string name, RecordingHealth health) : IWorker
    {
        public string Name => name;
        public int SignalsSeenWhileRunning = -1;

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            await onProgress(new OutputLine(OutputStream.StdOut, RateLimitLine));
            SignalsSeenWhileRunning = health.Signals.Count;
            return new WorkerResult(0, null, """{"files":["a.cs"],"repro":null,"notes":""}""", false, false, TimeSpan.FromMilliseconds(1));
        }
    }

    private sealed class NullStore : IEventStore
    {
        public Task<TaskEvent> AppendAsync<T>(string taskId, string type, T payload, CancellationToken ct = default) =>
            Task.FromResult(new TaskEvent(0, taskId, 0, type, DateTimeOffset.UnixEpoch, default));

        public Task<TaskEvent> AppendAsync<T>(string streamId, string type, T payload, EventScope scope, CancellationToken ct = default) =>
            Task.FromResult(new TaskEvent(0, streamId, 0, type, DateTimeOffset.UnixEpoch, default));

        public Task<IReadOnlyList<TaskEvent>> ReadAsync(string taskId, int afterSeq = 0, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TaskEvent>> ReadJobAsync(string jobId, long afterId = 0, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListJobIdsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListTaskIdsAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<TaskEvent>> ReadByTypesAsync(
            IReadOnlyCollection<string> types, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public void Report_feeds_the_health_only_for_a_quota_line()
    {
        var health = new RecordingHealth();

        Assert.False(QuotaSignalParser.Report(health, "claude", "sonnet", """{"type":"assistant"}"""));
        Assert.False(QuotaSignalParser.Report(null, "claude", "sonnet", RateLimitLine));
        Assert.True(QuotaSignalParser.Report(health, "claude", "sonnet", RateLimitLine));

        var (worker, signal, model) = Assert.Single(health.Signals);
        Assert.Equal(("claude", FailureClass.RateLimited, "sonnet"), (worker, signal.Class, model));
        Assert.Equal(TimeSpan.FromMilliseconds(2500), signal.RetryAfter);
    }

    [Fact]
    public async Task The_scout_feeds_quota_signals_while_the_worker_runs()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var health = new RecordingHealth();
        var worker = new ThrottledWorker("fake-scout", health);
        var options = Options.Create(new CapatazOptions { Scout = new ScoutOptions { Enabled = true, Worker = "fake-scout" } });
        var registry = new WorkerRegistry([worker]);
        var scout = Build.Scout(new NullStore(), registry, Build.WorkerCatalog(registry, options), options,
            TimeProvider.System, NullLogger<Scout>.Instance, health);
        var job = new JobCreated(repo.Path, "Fix the bug", null, null, ["fake-scout"], "main", repo.InitialCommit, false);

        await scout.ScoutAsync("job-1", job, new Subtask("s1", "Fix A", "Make A correct", ["a.cs"], [], "A passes", "fake-scout"),
            null, CancellationToken.None);

        Assert.Equal(1, worker.SignalsSeenWhileRunning);
        var (name, signal, _) = Assert.Single(health.Signals);
        Assert.Equal(("fake-scout", FailureClass.RateLimited), (name, signal.Class));
    }
}
