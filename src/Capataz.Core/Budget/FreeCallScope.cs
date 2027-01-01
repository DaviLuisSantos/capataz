using System.Collections.Concurrent;
using Capataz.Core.Contracts;
using Capataz.Core.Git;
using Microsoft.Data.Sqlite;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Capataz.Tests")]

namespace Capataz.Core.Budget;

/// <summary>The job is the session. A logical subtask keeps its identity across worker changes and resumes.</summary>
internal sealed class FreeCallScope : FreeCallContext, IDisposable
{
    private static readonly ConcurrentDictionary<string, FreeCallScope> Jobs = new();
    internal static new FreeCallScope? Current => FreeCallContext.Current as FreeCallScope;
    private readonly string directory;
    private readonly string session;
    private readonly FreeCallOptions options;
    private readonly Action<string> pause;
    private readonly TimeProvider clock;
    private readonly CancellationTokenSource stopped;
    private readonly object gate;
    private int paused;
    internal string? PauseReason { get; private set; }
    private readonly ConcurrentDictionary<string, RouteWatch> watches = new();
    private readonly FreeLimits leadLimits = new();

    /// <summary>
    /// Kept by who can give the work of this task to another free route: while it lives, running out of free models ends only
    /// the run, and <see cref="Refusal"/> says why.
    /// </summary>
    internal sealed class RouteWatch(FreeCallScope scope) : IDisposable
    {
        private readonly FreeLimits limits = new();
        internal FreeLimit? Refusal => limits.Nearest;
        internal void Decline(FreeLimit limit) => limits.Add(limit);
        public void Dispose() => scope.owner.watches.TryRemove(new KeyValuePair<string, RouteWatch>(scope.TaskId, this));
    }

    internal RouteWatch? WatchRoutes()
    {
        var watch = new RouteWatch(this);
        return Enforcing && owner.watches.TryAdd(TaskId, watch) ? watch : null;
    }

    internal override bool NoRouteLeft(FreeLimit limit)
    {
        if (!Paused && owner.watches.TryGetValue(TaskId, out var watch))
        {
            watch.Decline(limit);
            return true;
        }
        Stop(limit);
        return false;
    }

    /// <summary>Set once a free lead ran out of calls: from then on only another free lead may plan this job.</summary>
    internal FreeLimit? LeadLimit => owner.leadLimits.Nearest;
    internal void LeadOut(FreeLimit limit) => owner.leadLimits.Add(limit);
    internal override bool Enforcing => options.Enabled;
    internal string TaskId { get; }
    /// <summary>What the calls are made for (<see cref="FreeCallRoles"/>); null when nobody said.</summary>
    internal string? Role { get; }
    private readonly FreeCallScope owner;
    internal string? Worktree { get; set; }
    internal override CancellationToken Token => stopped.Token;
    internal override bool Paused => Volatile.Read(ref owner.paused) != 0;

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

    private FreeCallScope(FreeCallScope parent, string taskId, string? path, string? role)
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
        Role = role;
    }

    internal static IDisposable? EnterTask(string? job, string? taskId, string? path = null) =>
        job is not null && Jobs.TryGetValue(job, out var root)
            ? new FreeCallScope(root, taskId ?? "lead", path, FreeCallRoles.Worker).Enter() : null;

    /// <summary>The calls made until disposed are recorded with this role, in the same task; null outside a job with accounting.</summary>
    internal static IDisposable? EnterRole(string role) =>
        Current is { } scope ? new FreeCallScope(scope, scope.TaskId, scope.Worktree, role).Enter() : null;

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

    internal void Stop(FreeLimit limit) => Stop(limit.Detail, limit.RetryAt);

    /// <summary>The work of this task is now in a commit of its branch: the diff of an earlier pause must not be applied over it.</summary>
    internal void ForgetDiff()
    {
        if (Previous is { Diff.Length: > 0 } saved && saved.Step == TaskId)
            (saved with { Diff = "" }).Save(CheckpointPath);
    }

    internal override void Stop(string reason, DateTimeOffset? resumeAt = null)
    {
        if (!Enforcing || Interlocked.Exchange(ref owner.paused, 1) != 0)
            return;
        owner.PauseReason = reason;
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

    internal override void MarkPartial() => Note("partial=1");

    internal override void LocalRefusal() => Note("refused=refused+1");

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
                started TEXT, ceiling INTEGER, status INTEGER, day TEXT, role TEXT);
            CREATE INDEX IF NOT EXISTS by_session ON calls(session,bucket);
            CREATE INDEX IF NOT EXISTS by_task ON calls(session,task) WHERE ceiling IS NULL;
            """;
        schema.ExecuteNonQuery();
        // Databases from before the cap was counted per quota day and the calls had a role.
        foreach (var column in new[] { "day", "role" })
        {
            schema.CommandText = $"SELECT count(*) FROM pragma_table_info('calls') WHERE name='{column}'";
            if ((long)schema.ExecuteScalar()! > 0)
                continue;
            schema.CommandText = $"ALTER TABLE calls ADD COLUMN {column} TEXT";
            try { schema.ExecuteNonQuery(); }
            catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase)) { }
        }
        return connection;
    }

    internal sealed record Balance(bool Allowed, long Used, int? Ceiling, string Detail, DateTimeOffset? RetryAt)
    {
        internal FreeLimit Limit => new(Detail, RetryAt);
    }

    /// <summary>
    /// Whether the worker still has a free model to call in this job: the first that has, or the one that comes back first. Null
    /// when nothing here limits it. A <paramref name="model"/> is judged alone, as when the person fixed it; null = every model the
    /// worker may rotate to.
    /// </summary>
    internal Balance? RouteBalance(CapatazOptions settings, string worker, string? model, IFreeQuotaTracker? tracker = null,
        Func<string, string?>? environment = null)
    {
        if (!Enforcing)
            return null;
        Balance? nearest = null;
        foreach (var (provider, name) in Routes(settings, worker.ToLowerInvariant(), Workers.WorkerValues.Clean(model),
                     environment ?? Environment.GetEnvironmentVariable))
        {
            // OpenCode Zen does not go through the gateway: only its own allowance can hold it.
            if (provider == "opencode" && tracker?.GetSnapshot(provider, name) is not { DailyExhausted: true })
                return null;
            var balance = provider == "opencode"
                ? new Balance(false, 0, null, $"OpenCode · {name}", tracker!.GetSnapshot(provider, name).ResetsAt)
                : InspectRoute(provider, name, tracker);
            if (balance.Allowed)
                return balance;
            if (nearest is null || (balance.RetryAt ?? DateTimeOffset.MaxValue) < (nearest.RetryAt ?? DateTimeOffset.MaxValue))
                nearest = balance;
        }
        return nearest;
    }

    /// <summary>The free models a run of the worker may call, in order. A paid one does not keep a worker in a job limited to free calls.</summary>
    private static IEnumerable<(string Provider, string Model)> Routes(CapatazOptions settings, string worker, string? model,
        Func<string, string?> environment)
    {
        var mayUse = Privacy.DataScope.ModelFilter(worker);
        switch (worker)
        {
            case "gemini" when settings.Gemini.FreeTierOnly:
                var main = Workers.GeminiClient.IsAllowedFreeModel(settings.Gemini.Model, settings.Gemini.FreeModels)
                    ? settings.Gemini.Model.Trim()
                    : settings.Gemini.FreeModels.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m)
                        && !m.StartsWith("gemma", StringComparison.OrdinalIgnoreCase))?.Trim() ?? "gemini-4-hydrogen";
                return (model is not null ? [model] : Workers.GeminiWorker.BuildCandidates(main, settings.Gemini))
                    .Where(mayUse).Select(m => ("gemini", m));
            case "opencode":
                return (model is not null ? [model] : settings.OpenCode.Models.Select(m => m.Trim()))
                    .Where(m => Workers.OpenRouterLimits.IsFreeModel(m) && mayUse(m))
                    .Select(m => m.StartsWith("openrouter/", StringComparison.OrdinalIgnoreCase)
                        ? ("openrouter", m["openrouter/".Length..]) : ("opencode", m));
            case "openrouter":
                return (model is not null ? [model] : settings.OpenRouter.Models.Select(m => m.Trim()))
                    .Where(m => Workers.OpenRouterLimits.IsFreeModel(m) && mayUse(m)).Select(m => ("openrouter", m));
            case "free-http":
                return Workers.FreeHttpWorker.Routes(settings, environment, model).Where(r => mayUse(r.Id))
                    .Take(model is null ? int.MaxValue : 1).Select(r => (r.Provider, r.Model));
            default:
                return [];
        }
    }

    // The account's counters hold the cap; a model of it may also be out on its own.
    private Balance InspectRoute(string provider, string model, IFreeQuotaTracker? tracker)
    {
        var balance = Inspect(provider, model, tracker?.GetSnapshot(provider, provider == "gemini" ? model : null));
        return balance.Allowed && provider != "gemini" && tracker?.GetSnapshot(provider, model).CooldownUntil is { } until
            && until > clock.GetUtcNow()
            ? balance with { Allowed = false, Detail = $"{balance.Detail} · {until:O}", RetryAt = until }
            : balance;
    }

    // The preview never takes a slot. The send repeats this calculation inside an immediate transaction.
    internal Balance Inspect(string provider, string model, FreeQuotaSnapshot? snapshot)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        return ReadBalance(command, provider, model, snapshot);
    }

    private Balance ReadBalance(SqliteCommand command, string provider, string model, FreeQuotaSnapshot? snapshot)
    {
        var now = clock.GetUtcNow();
        var bucket = FreeCallIdentity.Key(session, "", provider, model);
        command.Parameters.AddWithValue("$session", session);
        command.Parameters.AddWithValue("$task", TaskId);
        command.Parameters.AddWithValue("$bucket", bucket);
        command.Parameters.AddWithValue("$gemini", FreeQuotaTracker.DayKey("gemini", now));
        command.Parameters.AddWithValue("$others", FreeQuotaTracker.DayKey("openrouter", now));
        // The cap is of the quota day of each provider. Calls recorded before the day was kept use the date they were sent.
        const string sameDay = "coalesce(day, substr(started, 1, 10)) = CASE provider WHEN 'gemini' THEN $gemini ELSE $others END";
        command.CommandText = $"""
            SELECT min(ceiling), count(*),
                   (SELECT count(*) FROM calls WHERE session=$session AND task=$task AND ceiling IS NULL AND {sameDay})
            FROM calls WHERE session=$session AND bucket=$bucket AND {sameDay}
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
        var count = ceiling.HasValue ? used : taskUsed;
        var quota = ceiling.HasValue ? $"sessão {used}/{ceiling}" : $"tarefa {taskUsed}/{options.UnknownLimit}";
        var day = snapshot?.DailyRequestLimit is { } daily ? $"dia {snapshot.UsedRequestsToday}/{daily}" : "dia desconhecido";
        var exhausted = snapshot is { DailyExhausted: true } ||
            snapshot?.DailyRequestLimit is { } today && snapshot.UsedRequestsToday >= today;
        var retry = exhausted ? snapshot?.ResetsAt :
            snapshot?.CooldownUntil is { } until && until > now ? until : (DateTimeOffset?)null;
        // At the cap the job may call it again once the quota of the provider renews.
        if (retry is null && count >= (ceiling ?? options.UnknownLimit))
            retry = FreeQuotaTracker.NextReset(provider, now);
        var allowed = !Enforcing || !exhausted && retry is null;
        var name = provider switch { "gemini" => "Gemini", "openrouter" => "OpenRouter", _ => provider };
        return new(allowed, count, ceiling, $"{name} · {quota} · {day}" +
            (retry is null ? "" : $" · {retry:O}"), retry);
    }

    // An unresolved send might have reached the provider. It still consumes a slot after a crash.
    private long Reserve(string provider, string model, FreeQuotaSnapshot? snapshot, out Balance balance)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        balance = ReadBalance(command, provider, model, snapshot);
        if (!balance.Allowed)
            return 0;
        command.CommandText = """
            INSERT INTO calls(session,task,bucket,model,provider,started,ceiling,day,role)
            VALUES($session,$task,$bucket,$model,$provider,$started,$ceiling,$day,$role) RETURNING id
            """;
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$model", model);
        var now = clock.GetUtcNow();
        command.Parameters.AddWithValue("$started", now.ToString("O"));
        command.Parameters.AddWithValue("$day", FreeQuotaTracker.DayKey(provider, now));
        command.Parameters.AddWithValue("$role", (object?)Role ?? DBNull.Value);
        command.Parameters.AddWithValue("$ceiling", (object?)balance.Ceiling ?? DBNull.Value);
        var id = (long)command.ExecuteScalar()!;
        transaction.Commit();
        return id;
    }

    protected override async Task<HttpResponseMessage> SendReservedAsync(HttpClient http, HttpRequestMessage request,
        HttpCompletionOption completion, CancellationToken token, string provider, string model, IFreeQuotaTracker? quota,
        Action? onSend)
    {
        long id;
        Balance balance;
        try
        {
            lock (owner.gate)
            {
                token.ThrowIfCancellationRequested();
                if (Paused) throw new Refused(Token);
                id = Reserve(provider, model, quota?.GetSnapshot(provider, provider == "gemini" ? model : null), out balance);
            }
            if (id == 0)
            {
                LocalRefusal();
                throw new Refused(Token, balance.Limit);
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
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Token);
            onSend?.Invoke();
            var response = await http.SendAsync(request, completion, linked.Token).ConfigureAwait(false);
            status = (int)response.StatusCode;
            return response;
        }
        finally
        {
            using var db = Open();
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
