using System.Globalization;
using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace Capataz.Core.Fleet;

/// <summary>
/// What the other installations sent, in <c>&lt;data&gt;/fleet.db</c>. Never in <c>capataz.db</c>: at startup the server
/// resumes the unfinished jobs it finds there, and these are of another machine. The file is made by the first batch.
/// </summary>
public sealed class FleetStore(string dataDirectory, TimeProvider time)
{
    public const string FileName = "fleet.db";

    /// <summary>Added to the ids read from here, so they come after the ids of the local log and never repeat one.</summary>
    private const long IdOffset = 1L << 40;

    private readonly string _path = Path.Combine(dataDirectory, FileName);
    private readonly Lock _schemaGate = new();
    private bool _ready;

    /// <summary>
    /// Stores the events not seen before and moves the cursor, both or neither. Returns where the installation is now.
    /// </summary>
    public async Task<FleetCursor> AppendAsync(FleetBatch batch, CancellationToken ct)
    {
        await using var db = Open(create: true)!;
        await using var transaction = db.BeginTransaction(deferred: false);
        var now = Text(time.GetUtcNow());
        var from = batch.Installation;
        await ExecuteAsync(db, transaction, """
            INSERT INTO installations(id, name, version, firstSeenAt, lastSeenAt) VALUES($id, $name, $version, $now, $now)
            ON CONFLICT(id) DO UPDATE SET name = $name, version = $version, lastSeenAt = $now
            """, ct, ("$id", from.Id), ("$name", from.Name), ("$version", from.Version), ("$now", now)).ConfigureAwait(false);

        foreach (var e in batch.Events)
        {
            await ExecuteAsync(db, transaction, """
                INSERT OR IGNORE INTO events(installation, taskId, seq, type, occurredAt, payload, jobId, subtaskId)
                VALUES($installation, $task, $seq, $type, $at, $payload, $job, $subtask)
                """, ct, ("$installation", from.Id), ("$task", e.TaskId), ("$seq", e.Seq), ("$type", e.Type), ("$at", Text(e.OccurredAt)),
                ("$payload", e.Payload.GetRawText()), ("$job", e.JobId), ("$subtask", e.SubtaskId)).ConfigureAwait(false);
        }

        if (batch.Upto is { } upto)
            await ExecuteAsync(db, transaction, "UPDATE installations SET cursorId = $cursor, cursorKey = $key WHERE id = $id", ct,
                ("$cursor", upto.Id), ("$key", upto.Key), ("$id", from.Id)).ConfigureAwait(false);

        FleetCursor cursor;
        await using (var command = Command(db, "SELECT cursorId, cursorKey FROM installations WHERE id = $id", ("$id", from.Id)))
        {
            command.Transaction = transaction;
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await reader.ReadAsync(ct).ConfigureAwait(false);
            cursor = new FleetCursor(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1));
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return cursor;
    }

    /// <summary>The installations that sent something, by name.</summary>
    public async Task<IReadOnlyList<FleetInstallation>> ListAsync(CancellationToken ct)
    {
        await using var db = Open(create: false);
        if (db is null)
            return [];
        await using var command = Command(db, """
            SELECT id, name, version, firstSeenAt, lastSeenAt, (SELECT count(*) FROM events WHERE installation = installations.id)
            FROM installations ORDER BY name COLLATE NOCASE, id
            """);
        var found = new List<FleetInstallation>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            found.Add(new FleetInstallation(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                Time(reader.GetString(3)), Time(reader.GetString(4)), reader.GetInt64(5)));
        return found;
    }

    /// <summary>The events of one installation, or of all the others when <paramref name="installation"/> is null.</summary>
    public IEventReader Reader(string? installation) => new EventReader(this, installation);

    private sealed class EventReader(FleetStore store, string? installation) : IEventReader
    {
        public async Task<IReadOnlyList<TaskEvent>> ReadJobAsync(string jobId, long afterId = 0, CancellationToken ct = default)
        {
            var events = await store.ReadAsync("jobId = $job AND id > $after", ct, installation,
                ("$job", jobId), ("$after", Math.Max(0, afterId - IdOffset))).ConfigureAwait(false);
            // What the job did before job.created (it was accepted, maybe resumed) is not read without job.accepted, which is not sent.
            return afterId > 0 ? events : [.. events.SkipWhile(e => e.Type != JobEventTypes.JobCreated)];
        }

        public async Task<IReadOnlyList<TaskEvent>> ReadByTypesAsync(
            IReadOnlyCollection<string> types, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
        {
            if (types.Count == 0)
                return [];
            var names = types.Select((type, i) => ($"$type{i}", (object?)type)).ToArray();
            return await store.ReadAsync(
                $"type IN ({string.Join(", ", names.Select(n => n.Item1))}) AND occurredAt >= $from AND occurredAt < $to", ct, installation,
                [.. names, ("$from", Text(from)), ("$to", Text(to))]).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<TaskEvent>> ReadAsync(
        string where, CancellationToken ct, string? installation, params (string, object?)[] values)
    {
        await using var db = Open(create: false);
        if (db is null)
            return [];
        var one = installation is null ? "" : " AND installation = $installation";
        await using var command = Command(db,
            $"SELECT id, taskId, seq, type, occurredAt, payload, jobId, subtaskId FROM events WHERE {where}{one} ORDER BY id",
            installation is null ? values : [.. values, ("$installation", installation)]);
        var events = new List<TaskEvent>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            using var payload = JsonDocument.Parse(reader.GetString(5));
            events.Add(new TaskEvent(IdOffset + reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3),
                Time(reader.GetString(4)), payload.RootElement.Clone(),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7)));
        }
        return events;
    }

    /// <summary>Null when there is no file and <paramref name="create"/> is false.</summary>
    private SqliteConnection? Open(bool create)
    {
        if (!create && !File.Exists(_path))
            return null;
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ToString());
        try
        {
            db.Open();
            lock (_schemaGate)
            {
                if (!_ready)
                {
                    using var schema = Command(db, """
                        PRAGMA journal_mode=WAL;
                        CREATE TABLE IF NOT EXISTS installations(
                            id TEXT PRIMARY KEY, name TEXT NOT NULL, version TEXT NOT NULL,
                            firstSeenAt TEXT NOT NULL, lastSeenAt TEXT NOT NULL,
                            cursorId INTEGER NOT NULL DEFAULT 0, cursorKey TEXT);
                        CREATE TABLE IF NOT EXISTS events(
                            id INTEGER PRIMARY KEY AUTOINCREMENT, installation TEXT NOT NULL, taskId TEXT NOT NULL, seq INTEGER NOT NULL,
                            type TEXT NOT NULL, occurredAt TEXT NOT NULL, payload TEXT NOT NULL, jobId TEXT, subtaskId TEXT,
                            UNIQUE(installation, taskId, seq));
                        CREATE INDEX IF NOT EXISTS events_by_type ON events(type, occurredAt);
                        CREATE INDEX IF NOT EXISTS events_by_job ON events(jobId);
                        """);
                    schema.ExecuteNonQuery();
                    _ready = true;
                }
            }
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static async Task ExecuteAsync(
        SqliteConnection db, SqliteTransaction transaction, string sql, CancellationToken ct, params (string, object?)[] values)
    {
        await using var command = Command(db, sql, values);
        command.Transaction = transaction;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static SqliteCommand Command(SqliteConnection db, string sql, params (string Name, object? Value)[] values)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    /// <summary>UTC with a fixed width, so the text sorts by time.</summary>
    private static string Text(DateTimeOffset at) => at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset Time(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}

/// <summary>Several logs read as one. The ids of each must not repeat those of the others.</summary>
public sealed class CombinedEventReader(params IReadOnlyList<IEventReader> readers) : IEventReader
{
    public Task<IReadOnlyList<TaskEvent>> ReadJobAsync(string jobId, long afterId = 0, CancellationToken ct = default) =>
        MergeAsync(r => r.ReadJobAsync(jobId, afterId, ct));

    public Task<IReadOnlyList<TaskEvent>> ReadByTypesAsync(
        IReadOnlyCollection<string> types, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) =>
        MergeAsync(r => r.ReadByTypesAsync(types, from, to, ct));

    private async Task<IReadOnlyList<TaskEvent>> MergeAsync(Func<IEventReader, Task<IReadOnlyList<TaskEvent>>> read)
    {
        var all = new List<TaskEvent>();
        foreach (var reader in readers)
            all.AddRange(await read(reader).ConfigureAwait(false));
        all.Sort((a, b) => a.Id.CompareTo(b.Id));
        return all;
    }
}
