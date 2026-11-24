using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Streaming;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Capataz.Core.Persistence;

public interface IEventStore
{
    /// <summary>Appends a durable event with the next sequence number for the task and publishes it live.</summary>
    Task<TaskEvent> AppendAsync<T>(string taskId, string type, T payload, CancellationToken ct = default);

    Task<IReadOnlyList<TaskEvent>> ReadAsync(string taskId, int afterSeq = 0, CancellationToken ct = default);

    Task<IReadOnlyList<string>> ListTaskIdsAsync(CancellationToken ct = default);
}

public sealed class EventRecord
{
    public long Id { get; set; }
    public required string TaskId { get; set; }
    public int Seq { get; set; }
    public required string Type { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public required string Payload { get; set; }
}

public sealed class CapatazDbContext(DbContextOptions<CapatazDbContext> options) : DbContext(options)
{
    public DbSet<EventRecord> Events => Set<EventRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var e = modelBuilder.Entity<EventRecord>();
        e.ToTable("events");
        e.HasKey(x => x.Id);
        e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
        e.Property(x => x.TaskId).HasColumnName("taskId").IsRequired();
        e.Property(x => x.Seq).HasColumnName("seq");
        e.Property(x => x.Type).HasColumnName("type").IsRequired();
        e.Property(x => x.OccurredAt).HasColumnName("occurredAt");
        e.Property(x => x.Payload).HasColumnName("payload").IsRequired();
        e.HasIndex(x => new { x.TaskId, x.Seq }).IsUnique();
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

    public async Task<TaskEvent> AppendAsync<T>(string taskId, string type, T payload, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(payload, CapatazJson.Options);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var last = await db.Events.Where(x => x.TaskId == taskId).MaxAsync(x => (int?)x.Seq, ct).ConfigureAwait(false) ?? 0;
            var record = new EventRecord
            {
                TaskId = taskId,
                Seq = last + 1,
                Type = type,
                OccurredAt = time.GetUtcNow(),
                Payload = json,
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

    public async Task<IReadOnlyList<string>> ListTaskIdsAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Events.AsNoTracking().Select(x => x.TaskId).Distinct().ToListAsync(ct).ConfigureAwait(false);
    }

    private static TaskEvent ToEvent(EventRecord r)
    {
        using var doc = JsonDocument.Parse(r.Payload);
        return new TaskEvent(r.Id, r.TaskId, r.Seq, r.Type, r.OccurredAt, doc.RootElement.Clone());
    }
}
