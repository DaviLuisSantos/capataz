using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Streaming;
using Capataz.Core.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Capataz.Core.Persistence;

/// <summary>What the statistics read: the log of this installation, or that of several (see <c>Fleet</c>).</summary>
public interface IEventReader
{
    /// <summary>All events of a job (its own stream and its subtasks' streams) in global id order.</summary>
    Task<IReadOnlyList<TaskEvent>> ReadJobAsync(string jobId, long afterId = 0, CancellationToken ct = default);

    /// <summary>Events of the given types with from &lt;= OccurredAt &lt; to, in global id order.</summary>
    Task<IReadOnlyList<TaskEvent>> ReadByTypesAsync(IReadOnlyCollection<string> types, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);
}

public interface IEventStore : IEventReader
{
    /// <summary>Appends a durable event with the next sequence number for the task and publishes it live.</summary>
    Task<TaskEvent> AppendAsync<T>(string taskId, string type, T payload, CancellationToken ct = default);

    Task<IReadOnlyList<TaskEvent>> ReadAsync(string taskId, int afterSeq = 0, CancellationToken ct = default);

    /// <summary>
    /// Appends an event that belongs to a job (and optionally one of its subtasks). The scope is recorded on the
    /// event; later appends to the same stream without a scope inherit the scope of the stream's first event.
    /// </summary>
    Task<TaskEvent> AppendAsync<T>(string streamId, string type, T payload, EventScope scope, CancellationToken ct = default);

    /// <summary>Streams that are jobs (streamId == jobId).</summary>
    Task<IReadOnlyList<string>> ListJobIdsAsync(CancellationToken ct = default);

    /// <summary>Task streams only; job streams are excluded.</summary>
    Task<IReadOnlyList<string>> ListTaskIdsAsync(CancellationToken ct = default);

    /// <summary>Task streams that may still be running or queued; a superset is fine, a finished one may be left out.</summary>
    Task<IReadOnlyList<string>> ListUnfinishedTaskIdsAsync(CancellationToken ct = default) => ListTaskIdsAsync(ct);

    /// <summary>Jobs that may still be running; same contract as <see cref="ListUnfinishedTaskIdsAsync"/>.</summary>
    Task<IReadOnlyList<string>> ListUnfinishedJobIdsAsync(CancellationToken ct = default) => ListJobIdsAsync(ct);

    /// <summary>The repositories any task or job was created for, without loading their streams.</summary>
    async Task<IReadOnlyList<string>> ListRepoPathsAsync(CancellationToken ct = default)
    {
        var events = await ReadByTypesAsync(
            [EventTypes.TaskCreated, JobEventTypes.JobCreated, JobEventTypes.JobAccepted],
            DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        return events
            .Select(e => e.Type == JobEventTypes.JobAccepted
                ? e.GetPayload<JobAccepted>().Request.RepoPath
                : e.Payload.GetProperty("repoPath").GetString())
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The latest events (newest first, at most <paramref name="max"/>) of <paramref name="type"/> since
    /// <paramref name="from"/> whose JSON payload contains <paramref name="fragment"/> verbatim.
    /// </summary>
    async Task<IReadOnlyList<TaskEvent>> FindByPayloadAsync(
        string type, string fragment, DateTimeOffset from, int max, CancellationToken ct = default)
    {
        var events = await ReadByTypesAsync([type], from, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        return events
            .Where(e => e.Payload.GetRawText().Contains(fragment, StringComparison.Ordinal))
            .OrderByDescending(e => e.Id)
            .Take(max)
            .ToList();
    }

    /// <summary>What the workers of the jobs said at the end of each run, newest first, read as it is asked for.</summary>
    async IAsyncEnumerable<FinalMessage> ReadFinalMessagesAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        var events = await ReadByTypesAsync([EventTypes.WorkerFinished], DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        foreach (var e in events.Reverse())
        {
            if (e.JobId is { } jobId && e.GetPayload<WorkerFinished>().FinalMessage is { Length: > 0 } text)
                yield return new FinalMessage(jobId, e.OccurredAt, text);
        }
    }
}

public sealed record FinalMessage(string JobId, DateTimeOffset OccurredAt, string Text);

public sealed record EventScope(string JobId, string? SubtaskId);

public sealed class EventRecord
{
    public long Id { get; set; }
    public required string TaskId { get; set; }
    public int Seq { get; set; }
    public required string Type { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public required string Payload { get; set; }
    public string? JobId { get; set; }
    public string? SubtaskId { get; set; }
}

/// <summary>One lesson learned about a repository (table repo_memories). FilesJson is a JSON array of paths.</summary>
public sealed class RepoMemoryRecord
{
    public long Id { get; set; }
    public required string RepoKey { get; set; }
    public required string Polarity { get; set; }
    public required string Text { get; set; }
    public required string FilesJson { get; set; }
    public required string SourceJobId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public string? WorkspaceId { get; set; }
    public string Kind { get; set; } = "pitfall";
    public string Status { get; set; } = "active";
    public string? Reason { get; set; }
    public string? CitationsJson { get; set; }
    public long? SupersededBy { get; set; }
    public string? Origin { get; set; }
    public int Helpful { get; set; }
    public int Harmful { get; set; }
    public DateTimeOffset? LastConfirmedAt { get; set; }
}

/// <summary>What happened in one finished job (table job_episodes). FilesJson and RepairsJson are JSON string arrays.</summary>
public sealed class JobEpisodeRecord
{
    public required string JobId { get; set; }
    public required string RepoKey { get; set; }
    public string? WorkspaceId { get; set; }
    public required string Request { get; set; }
    public required string FilesJson { get; set; }
    public required string Outcome { get; set; }
    public bool? TestPassed { get; set; }
    public required string RepairsJson { get; set; }
    public string? Detail { get; set; }
    public string? Commit { get; set; }
    public DateTimeOffset FinishedAt { get; set; }
}

/// <summary>Workspace (Project) record - mutable table separate from append-only events.</summary>
public sealed class WorkspaceRecord
{
    public required string Id { get; set; }
    public required string Name { get; set; }
    public string? Description { get; set; }
    public string? Icon { get; set; }
    public string? Color { get; set; }
    public string? RepoPath { get; set; }
    public string? DefaultBaseRef { get; set; }
    public string? Instructions { get; set; }
    public required string MemoryMode { get; set; }
    public string? DefaultWorker { get; set; }
    public string? DefaultModel { get; set; }
    public string? TestCommand { get; set; }
    public string? BuildCommand { get; set; }
    public bool? AutoMerge { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
    public required DateTimeOffset CreatedAt { get; set; }
    public required DateTimeOffset UpdatedAt { get; set; }
    public required string InstructionsMode { get; set; } = WorkspaceInstructionsModes.Manual;
    public string? PendingInstructions { get; set; }
    public string? PendingInstructionsReason { get; set; }
    public DateTimeOffset? PendingInstructionsAt { get; set; }
    public string? PreviousInstructions { get; set; }
    public DateTimeOffset? InstructionsUpdatedAt { get; set; }
    public required int JobsSinceInstructionsUpdate { get; set; } = 0;
    public required string DefaultMode { get; set; } = Workspaces.WorkspaceModes.Code;
    public string? McpServersJson { get; set; }
    public string? StarterPromptsJson { get; set; }
    public DateTimeOffset? PausedAt { get; set; }
    public string? PauseReason { get; set; }
    public DateTimeOffset? PausedUntil { get; set; }
}

/// <summary>Context item attached to a workspace (repo_path or note).</summary>
public sealed class WorkspaceContextItemRecord
{
    public required string Id { get; set; }
    public required string WorkspaceId { get; set; }
    public required string Kind { get; set; }
    public required string Label { get; set; }
    public required string Value { get; set; }
    public bool Pinned { get; set; }
    public int SortOrder { get; set; }
    public required DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Thread metadata for pinning, archiving, workspace moves, and split tracking.</summary>
public sealed class ThreadMetadataRecord
{
    public required string RootJobId { get; set; }
    public string? WorkspaceId { get; set; }
    public string? Title { get; set; }
    public bool Pinned { get; set; }
    public bool Archived { get; set; }
    public string? MovedFromWorkspaceId { get; set; }
    public string? SummaryCheckpoint { get; set; }
    public required DateTimeOffset CreatedAt { get; set; }
    public required DateTimeOffset UpdatedAt { get; set; }
}

public sealed class CapatazDbContext(DbContextOptions<CapatazDbContext> options) : DbContext(options)
{
    public DbSet<EventRecord> Events => Set<EventRecord>();
    public DbSet<RepoMemoryRecord> RepoMemories => Set<RepoMemoryRecord>();
    public DbSet<JobEpisodeRecord> JobEpisodes => Set<JobEpisodeRecord>();
    public DbSet<WorkspaceRecord> Workspaces => Set<WorkspaceRecord>();
    public DbSet<WorkspaceContextItemRecord> WorkspaceContextItems => Set<WorkspaceContextItemRecord>();
    public DbSet<ThreadMetadataRecord> ThreadMetadata => Set<ThreadMetadataRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var m = modelBuilder.Entity<RepoMemoryRecord>();
        m.ToTable("repo_memories");
        m.HasKey(x => x.Id);
        m.Property(x => x.Id).ValueGeneratedOnAdd();
        m.Property(x => x.RepoKey).IsRequired();
        m.Property(x => x.Polarity).IsRequired();
        m.Property(x => x.Text).IsRequired();
        m.Property(x => x.FilesJson).IsRequired();
        m.Property(x => x.SourceJobId).IsRequired();
        m.Property(x => x.WorkspaceId).IsRequired(false);
        m.HasIndex(x => new { x.RepoKey, x.WorkspaceId, x.ExpiresAt });

        var je = modelBuilder.Entity<JobEpisodeRecord>();
        je.ToTable("job_episodes");
        je.HasKey(x => x.JobId);
        je.HasIndex(x => new { x.RepoKey, x.FinishedAt });

        var w = modelBuilder.Entity<WorkspaceRecord>();
        w.ToTable("workspaces");
        w.HasKey(x => x.Id);
        w.Property(x => x.Id).HasMaxLength(32);
        w.Property(x => x.Name).IsRequired();
        w.Property(x => x.MemoryMode).IsRequired();
        w.Property(x => x.CreatedAt).IsRequired();
        w.Property(x => x.UpdatedAt).IsRequired();
        w.Property(x => x.InstructionsMode).IsRequired().HasDefaultValue(WorkspaceInstructionsModes.Manual);
        w.Property(x => x.JobsSinceInstructionsUpdate).IsRequired().HasDefaultValue(0);
        w.Property(x => x.DefaultMode).IsRequired().HasDefaultValue(WorkspaceModes.Code);
        w.HasIndex(x => new { x.ArchivedAt, x.UpdatedAt });

        var ci = modelBuilder.Entity<WorkspaceContextItemRecord>();
        ci.ToTable("workspace_context_items");
        ci.HasKey(x => x.Id);
        ci.Property(x => x.Id).HasMaxLength(32);
        ci.Property(x => x.WorkspaceId).IsRequired();
        ci.Property(x => x.Kind).IsRequired();
        ci.Property(x => x.Label).IsRequired();
        ci.Property(x => x.Value).IsRequired();
        ci.Property(x => x.CreatedAt).IsRequired();
        ci.HasOne<WorkspaceRecord>()
            .WithMany()
            .HasForeignKey(x => x.WorkspaceId)
            .OnDelete(DeleteBehavior.Cascade);
        ci.HasIndex(x => new { x.WorkspaceId, x.SortOrder });

        var tm = modelBuilder.Entity<ThreadMetadataRecord>();
        tm.ToTable("thread_metadata");
        tm.HasKey(x => x.RootJobId);
        tm.Property(x => x.RootJobId).HasMaxLength(32);
        tm.Property(x => x.WorkspaceId).IsRequired(false);
        tm.Property(x => x.CreatedAt).IsRequired();
        tm.Property(x => x.UpdatedAt).IsRequired();
        tm.HasOne<WorkspaceRecord>()
            .WithMany()
            .HasForeignKey(x => x.WorkspaceId)
            .OnDelete(DeleteBehavior.SetNull);
        tm.HasIndex(x => new { x.WorkspaceId, x.Archived, x.Pinned, x.UpdatedAt });

        var e = modelBuilder.Entity<EventRecord>();
        e.ToTable("events");
        e.HasKey(x => x.Id);
        e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
        e.Property(x => x.TaskId).HasColumnName("taskId").IsRequired();
        e.Property(x => x.Seq).HasColumnName("seq");
        e.Property(x => x.Type).HasColumnName("type").IsRequired();
        e.Property(x => x.OccurredAt).HasColumnName("occurredAt");
        e.Property(x => x.Payload).HasColumnName("payload").IsRequired();
        e.Property(x => x.JobId).HasColumnName("jobId");
        e.Property(x => x.SubtaskId).HasColumnName("subtaskId");
        e.HasIndex(x => new { x.TaskId, x.Seq }).IsUnique();
        e.HasIndex(x => x.JobId);
        e.HasIndex(x => new { x.Type, x.OccurredAt });
        // The first event of each stream: how startup walks the jobs without reading the whole log.
        e.HasIndex(x => x.TaskId).HasFilter("\"seq\" = 1");
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        GuardAppendOnly();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        GuardAppendOnly();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void GuardAppendOnly()
    {
        if (ChangeTracker.Entries<EventRecord>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("The event log is append-only: events cannot be updated or deleted.");
    }
}

/// <summary>Used only by `dotnet ef` at design time.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<CapatazDbContext>
{
    public CapatazDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<CapatazDbContext>().UseSqlite("Data Source=design-time.db").Options);
}

public sealed class SqliteEventStore(IDbContextFactory<CapatazDbContext> factory, TaskEventHub hub, TimeProvider time) : IEventStore
{
    // SQLite has a single writer anyway; one lock keeps seq assignment and publish order consistent.
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public Task<TaskEvent> AppendAsync<T>(string taskId, string type, T payload, CancellationToken ct = default) =>
        AppendCoreAsync(taskId, type, payload, null, ct);

    public Task<TaskEvent> AppendAsync<T>(string streamId, string type, T payload, EventScope scope, CancellationToken ct = default) =>
        AppendCoreAsync(streamId, type, payload, scope, ct);

    private async Task<TaskEvent> AppendCoreAsync<T>(string taskId, string type, T payload, EventScope? scope, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload, CapatazJson.Options);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var last = await db.Events.Where(x => x.TaskId == taskId).MaxAsync(x => (int?)x.Seq, ct).ConfigureAwait(false) ?? 0;
            var jobId = scope?.JobId;
            var subtaskId = scope?.SubtaskId;
            if (scope is null && last > 0)
            {
                // Inherit the scope of the stream's first event.
                var first = await db.Events.AsNoTracking()
                    .Where(x => x.TaskId == taskId && x.Seq == 1)
                    .Select(x => new { x.JobId, x.SubtaskId })
                    .FirstOrDefaultAsync(ct).ConfigureAwait(false);
                jobId = first?.JobId;
                subtaskId = first?.SubtaskId;
            }
            var record = new EventRecord
            {
                TaskId = taskId,
                Seq = last + 1,
                Type = type,
                OccurredAt = time.GetUtcNow(),
                Payload = json,
                JobId = jobId,
                SubtaskId = subtaskId,
            };
            db.Events.Add(record);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            var evt = ToEvent(record);
            hub.Publish(StreamEvent.FromDurable(evt));
            return evt;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<TaskEvent>> ReadAsync(string taskId, int afterSeq = 0, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.Events.AsNoTracking()
            .Where(x => x.TaskId == taskId && x.Seq > afterSeq)
            .OrderBy(x => x.Seq)
            .ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(ToEvent).ToList();
    }

    public async Task<IReadOnlyList<TaskEvent>> ReadJobAsync(string jobId, long afterId = 0, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.Events.AsNoTracking()
            .Where(x => x.JobId == jobId && x.Id > afterId)
            .OrderBy(x => x.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(ToEvent).ToList();
    }

    public async Task<IReadOnlyList<string>> ListJobIdsAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Events.AsNoTracking()
            .Where(x => x.JobId == x.TaskId)
            .Select(x => x.TaskId).Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ListTaskIdsAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var jobs = db.Events.Where(x => x.JobId == x.TaskId).Select(x => x.TaskId);
        return await db.Events.AsNoTracking()
            // The quota logs and the route shadow records outside a job are streams of their own, not tasks.
            .Where(x => !jobs.Contains(x.TaskId)
                        && x.TaskId != Capataz.Core.Budget.QuotaLog.StreamId
                        && x.TaskId != Capataz.Core.Budget.FreeQuotaTracker.StreamId
                        && x.TaskId != Capataz.Core.Routing.EventStoreRouteShadowSink.StreamId)
            .Select(x => x.TaskId).Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ListUnfinishedTaskIdsAsync(CancellationToken ct = default)
    {
        // A task stream is open while no terminal event follows its creation or its last (re)start.
        var sql = $"""
            SELECT DISTINCT s.taskId AS Value FROM events s
            WHERE s.type IN ({Quoted(EventTypes.TaskCreated, EventTypes.WorktreeCreated, EventTypes.WorkerStarted, EventTypes.VerifyStarted)})
              AND s.jobId IS NOT s.taskId
              AND NOT EXISTS (SELECT 1 FROM events t WHERE t.taskId = s.taskId AND t.seq > s.seq
                  AND t.type IN ({Quoted(EventTypes.TaskCompleted, EventTypes.TaskFailed, EventTypes.TaskCancelled)}))
            ORDER BY s.taskId
            """;
        return await QueryStringsAsync(sql, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ListUnfinishedJobIdsAsync(CancellationToken ct = default)
    {
        const string open = "SELECT s.taskId AS Value FROM events s WHERE {0} AND s.jobId = s.taskId "
            + "AND NOT EXISTS (SELECT 1 FROM events t WHERE t.taskId = s.taskId AND t.seq > s.seq AND t.type IN ({1}))";
        var terminal = Quoted(JobEventTypes.JobCompleted, JobEventTypes.JobFailed, JobEventTypes.JobCancelled);
        var sql = string.Format(open, "s.seq = 1", terminal)
            + " UNION "
            + string.Format(open, $"s.type IN ({Quoted(JobEventTypes.PlanApproved, JobEventTypes.JobResumed)})", terminal)
            + " ORDER BY 1";
        return await QueryStringsAsync(sql, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ListRepoPathsAsync(CancellationToken ct = default)
    {
        var sql = $"""
            SELECT DISTINCT COALESCE(json_extract(payload, '$.repoPath'), json_extract(payload, '$.request.repoPath'), '') AS Value
            FROM events WHERE type IN ({Quoted(EventTypes.TaskCreated, JobEventTypes.JobCreated, JobEventTypes.JobAccepted)})
            """;
        return await QueryStringsAsync(sql, ct).ConfigureAwait(false);
    }

    /// <summary>For the event type constants only: nothing from outside the code may reach this.</summary>
    private static string Quoted(params string[] constants) => string.Join(", ", constants.Select(c => $"'{c}'"));

    private async Task<IReadOnlyList<string>> QueryStringsAsync(string sql, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
#pragma warning disable EF1002 // Built from constants only.
        return await db.Database.SqlQueryRaw<string>(sql).ToListAsync(ct).ConfigureAwait(false);
#pragma warning restore EF1002
    }

    public async Task<IReadOnlyList<TaskEvent>> ReadByTypesAsync(IReadOnlyCollection<string> types, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        if (types.Count == 0)
            return [];
        // EF does not translate DateTimeOffset comparisons on SQLite. The column is UTC text in the provider's format,
        // which sorts chronologically, so the range is compared as text.
        var args = new List<object>(types) { Stored(from), Stored(to) };
        var placeholders = string.Join(", ", Enumerable.Range(0, types.Count).Select(i => $"{{{i}}}"));
        var sql = $"SELECT * FROM events WHERE type IN ({placeholders}) "
            + $"AND occurredAt >= {{{types.Count}}} AND occurredAt < {{{types.Count + 1}}}";
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
#pragma warning disable EF1002 // Only placeholders are interpolated; the values are parameters.
        var rows = await db.Events.FromSqlRaw(sql, args.ToArray()).AsNoTracking()
            .OrderBy(x => x.Id)
            .ToListAsync(ct).ConfigureAwait(false);
#pragma warning restore EF1002
        return rows.Select(ToEvent).ToList();
    }

    private static string Stored(DateTimeOffset value) =>
        value.ToUniversalTime().ToString(@"yyyy\-MM\-dd HH\:mm\:ss.FFFFFFFzzz", CultureInfo.InvariantCulture);

    public async Task<IReadOnlyList<TaskEvent>> FindByPayloadAsync(
        string type, string fragment, DateTimeOffset from, int max, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.Events.AsNoTracking()
            .Where(x => x.Type == type && x.Payload.Contains(fragment))
            .OrderByDescending(x => x.Id)
            .Take(max)
            .ToListAsync(ct).ConfigureAwait(false);
        // DateTimeOffset comparisons are not reliably translated by the SQLite provider; filter in memory.
        return rows.Where(r => r.OccurredAt >= from).Select(ToEvent).ToList();
    }

    public async IAsyncEnumerable<FinalMessage> ReadFinalMessagesAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        // Only the message leaves the database, and the rows come one by one: a search stops at the ones it needs.
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = db.Database.SqlQuery<FinalMessage>($"""
            SELECT jobId AS JobId, occurredAt AS OccurredAt, json_extract(payload, '$.finalMessage') AS Text
            FROM events
            WHERE type = {EventTypes.WorkerFinished} AND jobId IS NOT NULL AND json_extract(payload, '$.finalMessage') <> ''
            ORDER BY occurredAt DESC
            """).AsAsyncEnumerable();
        await foreach (var row in rows.WithCancellation(ct).ConfigureAwait(false))
            yield return row;
    }

    private static TaskEvent ToEvent(EventRecord r)
    {
        using var doc = JsonDocument.Parse(r.Payload);
        return new TaskEvent(r.Id, r.TaskId, r.Seq, r.Type, r.OccurredAt, doc.RootElement.Clone(), r.JobId, r.SubtaskId);
    }
}
