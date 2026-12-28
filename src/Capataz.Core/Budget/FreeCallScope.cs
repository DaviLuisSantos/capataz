using System.Collections.Concurrent;
using Capataz.Core.Contracts;
using Capataz.Core.Git;
using Microsoft.Data.Sqlite;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Capataz.Tests")]

namespace Capataz.Core.Budget;

/// <summary>The job is the session. A logical subtask keeps its identity across worker changes and resumes.</summary>
internal sealed class FreeCallScope : IDisposable
{
    private static readonly AsyncLocal<FreeCallScope?> Local = new();
    private static readonly ConcurrentDictionary<string, FreeCallScope> Jobs = new();
    internal static FreeCallScope? Current => Local.Value;
    private readonly string directory;
    private readonly string session;
    private readonly FreeCallOptions options;
    private readonly Action<string> pause;
    private readonly TimeProvider clock;
    private readonly CancellationTokenSource stopped;
    private readonly object gate;
    private int paused;
    private int blocked;
    internal bool Enforcing => options.Enabled;
    internal string TaskId { get; }
    internal sealed class Refused(CancellationToken token) : OperationCanceledException(token);
    private readonly FreeCallScope owner;
    internal string? Worktree { get; set; }
    internal CancellationToken Token => stopped.Token;
    internal bool Paused => Volatile.Read(ref owner.paused) != 0;

    internal FreeCallScope(string root, string session, FreeCallOptions options, TimeProvider clock, Action<string> pause)
    {
        options.Validate();
        gate = new();
        stopped = new();
        this.options = options;
        this.session = session;
        this.clock = clock;
        this.pause = pause;
        directory = Path.Combine(root, "free-calls");
        Directory.CreateDirectory(directory);
        owner = this;
        TaskId = "lead";
        using var db = Open();
        using var start = db.CreateCommand();
        start.CommandText = """
            INSERT INTO sessions(session,started,economy) VALUES($session,$at,$mode)
            ON CONFLICT(session) DO UPDATE SET partial=1 WHERE economy != excluded.economy
            """;
        start.Parameters.AddWithValue("$session", session);
        start.Parameters.AddWithValue("$at", clock.GetUtcNow().ToString("O"));
        start.Parameters.AddWithValue("$mode", options.Enabled);
        start.ExecuteNonQuery();
        if (!Jobs.TryAdd(session, this))
            throw new InvalidOperationException("Duplicate free call session");
    }

    private FreeCallScope(FreeCallScope parent, string taskId, string? path)
    {
        owner = parent.owner;
        stopped = owner.stopped;
        gate = owner.gate;
        directory = parent.directory;
        session = parent.session;
        options = parent.options;
        clock = parent.clock;
        pause = parent.pause;
        TaskId = taskId;
        Worktree = path;
    }

    internal static IDisposable? EnterTask(string? job, string? taskId, string? path = null) =>
        job is not null && Jobs.TryGetValue(job, out var root)
            ? new FreeCallScope(root, taskId ?? "lead", path).Enter() : null;

    internal IDisposable Enter()
    {
        var previous = Local.Value;
        Local.Value = this;
        return new Restore(previous);
    }

    private sealed class Restore(FreeCallScope? previous) : IDisposable
    {
        public void Dispose() => Local.Value = previous;
    }

    private static string CheckpointFile(string directory, string session) =>
        Path.Combine(directory, FreeCallIdentity.Key(session, "", "checkpoint", null) + ".json");

    internal string CheckpointPath => CheckpointFile(directory, session);

    internal static QuotaCheckpoint? ReadCheckpoint(string root, string session) =>
        QuotaCheckpoint.Load(CheckpointFile(Path.Combine(root, "free-calls"), session));

    internal QuotaCheckpoint? Previous => QuotaCheckpoint.Load(CheckpointPath);

    private static async Task<string> CaptureAsync(string path, CancellationToken token)
    {
        // A private index includes new, non-ignored files without staging anything for the user.
        var index = Path.Combine(Path.GetTempPath(), $"capataz-{Guid.NewGuid():N}.index");
        var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index };
        var git = new GitClient();
        try
        {
            var head = await git.RunAsync(path, ["read-tree", "HEAD"], env, token).ConfigureAwait(false);
            if (head.ExitCode != 0) return "";
            var added = await git.RunAsync(path, ["add", "--intent-to-add", "--all", "--", "."], env, token).ConfigureAwait(false);
            var diff = await git.RunAsync(path, ["diff", "--binary", "--no-ext-diff", "--no-textconv", "HEAD", "--"],
                added.ExitCode == 0 ? env : null, token).ConfigureAwait(false);
            return diff.ExitCode == 0 ? diff.StdOut : "";
        }
        finally
        {
            File.Delete(index);
            File.Delete(index + ".lock");
        }
    }

    internal async Task RestoreChangesAsync(string path, CancellationToken ct)
    {
        if (Previous is not { } saved || saved.Step != TaskId || saved.Diff.Length == 0)
            return;
        var patch = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".patch");
        try
        {
            await File.WriteAllTextAsync(patch, saved.Diff, ct).ConfigureAwait(false);
            var git = new GitClient();
            var check = await git.RunAsync(path, ["apply", "--reverse", "--check", patch], ct).ConfigureAwait(false);
            if (check.ExitCode == 0)
                return;
            // git apply is atomic by default. Never force a patch over a changed base.
            var applied = await git.RunAsync(path, ["apply", "--whitespace=nowarn", patch], ct).ConfigureAwait(false);
            if (applied.ExitCode != 0)
            {
                Stop($"Quota checkpoint for {TaskId} conflicts with the current worktree.");
                throw new OperationCanceledException(Token);
            }
        }
        finally { File.Delete(patch); }
    }

    internal void Stop(string reason, DateTimeOffset? resumeAt = null)
    {
        if (!Enforcing || Interlocked.Exchange(ref owner.paused, 1) != 0)
            return;
        try
        {
            Note("pauses=pauses+1");
            var diff = "";
            if (Worktree is { } worktree && Directory.Exists(worktree))
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                diff = CaptureAsync(worktree, deadline.Token).GetAwaiter().GetResult();
            }
            if (diff.Length == 0 && Previous is { } saved && saved.Step == TaskId && Worktree is null)
                diff = saved.Diff;
            new QuotaCheckpoint(TaskId, diff, owner.PendingTest, resumeAt).Save(CheckpointPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            new QuotaCheckpoint(TaskId, "", owner.PendingTest, resumeAt).Save(CheckpointPath);
        }
        finally
        {
            try { pause(reason); }
            finally { owner.stopped.Cancel(); }
        }
    }

    internal string PendingTest { get; init; } = "";

    internal void MarkPartial() => Note("partial=1");

    internal void LocalRefusal() => Note("refused=refused+1");

    private void Note(string assignment)
    {
        using var db = Open();
        using var update = db.CreateCommand();
        update.CommandText = $"UPDATE sessions SET {assignment} WHERE session=$session";
        update.Parameters.AddWithValue("$session", session);
        update.ExecuteNonQuery();
    }

    public static void InitializeTelemetry(string root, DateTimeOffset now)
    {
        var directory = Path.Combine(root, "free-calls");
        Directory.CreateDirectory(directory);
        using var db = OpenDirectory(directory);
        using var begin = db.CreateCommand();
        begin.CommandText = """
            CREATE TABLE IF NOT EXISTS tracking(id INTEGER PRIMARY KEY, since TEXT NOT NULL);
            INSERT OR IGNORE INTO tracking(id,since) VALUES(1,$now);
            """;
        begin.Parameters.AddWithValue("$now", now.ToUniversalTime().ToString("O"));
        begin.ExecuteNonQuery();
    }

    private SqliteConnection Open() => OpenDirectory(directory);

    private static SqliteConnection OpenDirectory(string directory)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "reservations.db"), Pooling = false
        }.ToString());
        try
        {
            connection.Open();
        }
        catch
        {
            connection.Dispose();
            throw;
        }
        using var schema = connection.CreateCommand();
        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS sessions(
                session TEXT PRIMARY KEY, started TEXT NOT NULL, economy INTEGER NOT NULL,
                partial INTEGER NOT NULL DEFAULT 0, pauses INTEGER NOT NULL DEFAULT 0, refused INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS by_start ON sessions(started);
            CREATE TABLE IF NOT EXISTS calls(
                id INTEGER PRIMARY KEY, session TEXT, task TEXT, bucket TEXT, model TEXT, provider TEXT,
                started TEXT, ceiling INTEGER, status INTEGER);
            CREATE INDEX IF NOT EXISTS by_session ON calls(session,bucket);
            CREATE INDEX IF NOT EXISTS by_task ON calls(session,task) WHERE ceiling IS NULL;
            """;
        schema.ExecuteNonQuery();
        return connection;
    }

    // An unresolved send might have reached the provider. It still consumes a slot after a crash.
    private long Reserve(string provider, string model, FreeQuotaSnapshot? snapshot)
    {
        var bucket = FreeCallIdentity.Key(session, "", provider, model);
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$session", session);
        command.Parameters.AddWithValue("$task", TaskId);
        command.Parameters.AddWithValue("$bucket", bucket);
        command.CommandText = """
            SELECT min(ceiling), count(*),
                   (SELECT count(*) FROM calls WHERE session=$session AND task=$task AND ceiling IS NULL)
            FROM calls WHERE session=$session AND bucket=$bucket
            """;
        int? ceiling;
        long used;
        long taskUsed;
        using (var reader = command.ExecuteReader())
        {
            reader.Read();
            ceiling = reader.IsDBNull(0) ? null : reader.GetInt32(0);
            used = reader.GetInt64(1);
            taskUsed = reader.GetInt64(2);
        }
        if (used == 0 && snapshot?.DailyRequestLimit is int limit)
            ceiling = FreeSessionLimit.Ceiling(Math.Max(0, limit - snapshot.UsedRequestsToday),
                options.ReservePercent, options.UnknownLimit);
        // Other jobs can reduce the actual remaining balance during this session.
        if (Enforcing && ceiling.HasValue && snapshot?.DailyRequestLimit is { } today && snapshot.UsedRequestsToday >= today)
            return 0;
        if (Enforcing && (ceiling.HasValue ? used >= ceiling.Value : taskUsed >= options.UnknownLimit))
            return 0;
        command.CommandText = """
            INSERT INTO calls(session,task,bucket,model,provider,started,ceiling)
            VALUES($session,$task,$bucket,$model,$provider,$started,$ceiling) RETURNING id
            """;
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$model", model);
        command.Parameters.AddWithValue("$started", clock.GetUtcNow().ToString("O"));
        command.Parameters.AddWithValue("$ceiling", (object?)ceiling ?? DBNull.Value);
        var id = (long)command.ExecuteScalar()!;
        transaction.Commit();
        return id;
    }

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request,
        HttpCompletionOption completion, CancellationToken token, string provider, string model, IFreeQuotaTracker? quota,
        bool free = true, Action? onSend = null)
    {
        var scope = Current;
        if (scope is null || !free)
        {
            onSend?.Invoke();
            return await http.SendAsync(request, completion, token).ConfigureAwait(false);
        }
        long id;
        try
        {
            lock (scope.owner.gate)
            {
                token.ThrowIfCancellationRequested();
                if (scope.Paused || Volatile.Read(ref scope.owner.blocked) != 0) throw new Refused(scope.Token);
                id = scope.Reserve(provider, model, quota?.GetSnapshot(provider, provider == "gemini" ? model : null));
            }
            if (id == 0)
            {
                scope.LocalRefusal();
                scope.Stop($"Free call limit reached ({provider}, {scope.TaskId})");
                throw new Refused(scope.Token);
            }
        }
        catch
        {
            if (quota is FreeQuotaTracker tracker)
                tracker.ReleaseUnsent(provider, model);
            throw;
        }
        int status = -1;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, scope.Token);
            onSend?.Invoke();
            var response = await http.SendAsync(request, completion, linked.Token).ConfigureAwait(false);
            status = (int)response.StatusCode;
            if (status == 429 && scope.Enforcing)
            {
                // Close admission before reading the error body or saving a potentially large diff.
                Interlocked.Exchange(ref scope.owner.blocked, 1);
                try
                {
                    var now = scope.clock.GetUtcNow();
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var body = await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false);
                    var daily = provider == "gemini" ? Workers.GeminiClient.IsDailyQuotaError(body, body)
                        : Workers.OpenRouterLimits.SaysDailyFreeLimit(body);
                    var delay = provider == "gemini"
                        ? Workers.GeminiClient.RetrySeconds(response, body, now)
                        : Workers.OpenRouterClient.RetrySeconds(response, now);
                    if (provider == "gemini")
                        quota?.RecordAttempt(provider, model, 0, true, daily, cooldownSeconds: daily ? null : delay);
                    var retryAt = daily ? quota?.GetSnapshot(provider, model).ResetsAt : now.AddSeconds(delay);
                    scope.Stop($"HTTP 429 ({provider}, {model})", retryAt);
                }
                finally
                {
                    response.Dispose();
                    if (!scope.Paused)
                        scope.Stop($"HTTP 429 ({provider}, {model})", scope.clock.GetUtcNow().AddMinutes(1));
                }
                throw new OperationCanceledException(scope.Token);
            }
            return response;
        }
        finally
        {
            using var db = scope.Open();
            using var done = db.CreateCommand();
            done.CommandText = "UPDATE calls SET status=$status WHERE id=$id";
            done.Parameters.AddWithValue("$status", status);
            done.Parameters.AddWithValue("$id", id);
            done.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        if (owner == this)
        {
            Jobs.TryRemove(session, out _);
            stopped.Dispose();
        }
    }
}
