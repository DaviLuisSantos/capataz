using Microsoft.Extensions.Options;

namespace Capataz.Core.Workers;

public enum CircuitState { Closed, Open, HalfOpen }

public sealed record WorkerHealthStatus(
    string Worker,
    bool Healthy,
    int ConsecutiveFailures,
    DateTimeOffset? CircuitOpenUntil,
    string? LastFailureReason,
    string? Model = null,
    CircuitState State = CircuitState.Closed);

public interface IWorkerHealth
{
    /// <summary>Does not change any state.</summary>
    bool IsAvailable(string worker, string? model = null);
    WorkerHealthStatus GetStatus(string worker, string? model = null);

    /// <summary>In <see cref="CircuitState.HalfOpen"/> reserves the single probe; false = unavailable.</summary>
    bool TryAcquire(string worker, string? model = null);
    void RecordSuccess(string worker, string? model = null);
    void RecordFailure(string worker, string reason, string? model = null);

    /// <summary>A quota notice read from the worker's output (see <see cref="QuotaSignalParser"/>).</summary>
    void RecordQuotaSignal(string worker, QuotaFailureSignal signal, string? model = null) { }
}

/// <summary>
/// Three-state circuit breaker over two keys: the execution one (<c>w:worker|m:model</c>), punished by transient
/// infrastructure failures, and the quota one (<c>q:scope</c>), shared by everything on the same account and punished by
/// rate limits and auth/billing failures. A worker is available only when both are free. Failures of user code, stuck
/// runs and denied actions do not count. Only the auth/billing openings survive a restart.
/// </summary>
public sealed class WorkerHealthTracker : IWorkerHealth
{
    private sealed class Circuit
    {
        public CircuitState State;
        /// <summary>End of the opening or of the rate-limit block.</summary>
        public DateTimeOffset? BlockedUntil;
        /// <summary>Lease of the half-open probe: a run that never reports back cannot hold the key forever.</summary>
        public DateTimeOffset? ProbeUntil;
        public int ConsecutiveFailures;
        public int ConsecutiveOpens;
        public int HalfOpenSuccesses;
        public bool Fatal;
        public string? LastReason;
        public DateTimeOffset LastFailureAt;
        /// <summary>One bucket per minute of the sliding window.</summary>
        public readonly List<(long Minute, int Total, int Failed)> Window = [];
    }

    private readonly IOptions<CapatazOptions>? _options;
    private readonly TimeProvider _time;
    private readonly IHealthStore? _store;
    private readonly RateLimitTelemetry? _telemetry;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Circuit> _circuits = new(StringComparer.OrdinalIgnoreCase);

    public WorkerHealthTracker(
        IOptions<CapatazOptions> options,
        TimeProvider time,
        IHealthStore store,
        RateLimitTelemetry telemetry)
    {
        _options = options;
        _time = time ?? TimeProvider.System;
        _store = store;
        _telemetry = telemetry;

        var now = _time.GetUtcNow();
        foreach (var open in store?.Load() ?? [])
        {
            if (open.OpenUntil <= now)
                continue;
            _circuits[open.Key] = new Circuit
            {
                State = CircuitState.Open,
                BlockedUntil = open.OpenUntil,
                Fatal = true,
                ConsecutiveFailures = 1,
                ConsecutiveOpens = 1,
                LastReason = open.Reason,
                LastFailureAt = now,
            };
        }
    }

    private CircuitBreakerOptions Config => _options?.Value.CircuitBreaker ?? new CircuitBreakerOptions();

    public bool IsAvailable(string worker, string? model = null)
    {
        if (!Config.Enabled || string.IsNullOrWhiteSpace(worker))
            return true;

        var (execution, quota) = Keys(worker, model);
        var now = _time.GetUtcNow();
        lock (_gate)
            return IsFree(Find(execution), now) && IsFree(Find(quota), now);
    }

    public bool TryAcquire(string worker, string? model = null)
    {
        var cfg = Config;
        if (!cfg.Enabled || string.IsNullOrWhiteSpace(worker))
            return true;

        var (execution, quota) = Keys(worker, model);
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            Circuit?[] circuits = [Find(execution), Find(quota)];
            // Both or none: a refusal must not keep the probe of the other key.
            if (!circuits.All(c => IsFree(c, now)))
                return false;

            foreach (var circuit in circuits)
            {
                if (circuit is null || circuit.State == CircuitState.Closed)
                    continue;
                circuit.State = CircuitState.HalfOpen;
                circuit.ProbeUntil = now + Ceiling(cfg);
            }
            return true;
        }
    }

    public WorkerHealthStatus GetStatus(string worker, string? model = null)
    {
        if (string.IsNullOrWhiteSpace(worker))
            return new WorkerHealthStatus(worker, true, 0, null, null, model);

        var enabled = Config.Enabled;
        var (execution, quota) = Keys(worker, model);
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            var circuits = new[] { Find(execution), Find(quota) }.OfType<Circuit>().ToList();
            if (circuits.Count == 0)
                return new WorkerHealthStatus(worker, true, 0, null, null, model);

            var states = circuits.Select(c => StateOf(c, now)).ToList();
            var state = states.Contains(CircuitState.Open) ? CircuitState.Open
                : states.Contains(CircuitState.HalfOpen) ? CircuitState.HalfOpen
                : CircuitState.Closed;
            var until = circuits.Max(c => c.BlockedUntil > now ? c.BlockedUntil : null);
            var reason = circuits
                .Where(c => c.LastReason is not null)
                .OrderByDescending(c => c.BlockedUntil > now ? c.BlockedUntil : null)
                .ThenByDescending(c => c.LastFailureAt)
                .FirstOrDefault()?.LastReason;

            return new WorkerHealthStatus(worker, !enabled || circuits.All(c => IsFree(c, now)),
                circuits.Max(c => c.ConsecutiveFailures), until, reason, model, state);
        }
    }

    public void RecordSuccess(string worker, string? model = null)
    {
        if (string.IsNullOrWhiteSpace(worker))
            return;

        var cfg = Config;
        var (execution, quota) = Keys(worker, model);
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            // The execution key is created even without failures: the failure rate needs the successes.
            var closedFatal = Succeed(GetOrCreate(execution), now, cfg);
            if (Find(quota) is { } shared)
                closedFatal |= Succeed(shared, now, cfg);
            if (closedFatal)
                Persist(now);
        }
    }

    public void RecordFailure(string worker, string reason, string? model = null)
    {
        var cfg = Config;
        if (!cfg.Enabled || string.IsNullOrWhiteSpace(worker))
            return;

        var failure = FailureClassifier.Classify(reason);
        var (execution, quota) = Keys(worker, model);
        var now = _time.GetUtcNow();
        // The wait of a reset time or date counts from this tracker's clock, the one the circuit opens by.
        var retryAfter = FailureClassifier.ParseRetryAfter(reason, now);
        lock (_gate)
        {
            // Any outcome resolves the probe, also the ones that do not punish.
            foreach (var circuit in new[] { Find(execution), Find(quota) })
            {
                if (circuit is not null)
                    circuit.ProbeUntil = null;
            }

            switch (failure.Class)
            {
                case FailureClass.RateLimited:
                    Throttle(GetOrCreate(quota), reason, retryAfter, now, cfg);
                    break;
                case FailureClass.ProviderAuthOrBilling:
                    Fail(GetOrCreate(quota), reason, retryAfter, fatal: true, now, cfg);
                    Persist(now);
                    break;
                case FailureClass.QuotaExhausted:
                    // "Resets in 114h59m23s" in the reason is an explicit reset even when the classifier did not read it.
                    OpenQuota(GetOrCreate(quota), worker, reason, resetsAt: null,
                        retryAfter: retryAfter ?? QuotaSignalParser.ParseResetsIn(reason), now, cfg);
                    Persist(now);
                    break;
                case FailureClass.TransientInfra:
                    Fail(GetOrCreate(execution), reason, retryAfter, fatal: false, now, cfg);
                    break;
            }
        }
    }

    public void RecordQuotaSignal(string worker, QuotaFailureSignal signal, string? model = null)
    {
        var cfg = Config;
        if (!cfg.Enabled || string.IsNullOrWhiteSpace(worker) || signal is null)
            return;
        if (signal.Class is not (FailureClass.RateLimited or FailureClass.QuotaExhausted))
            return;

        var (_, quota) = Keys(worker, model);
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (signal.Class == FailureClass.RateLimited)
            {
                var wait = signal.RetryAfter;
                if (wait is null && signal.ResetsAt is { } at && at > now)
                    wait = at - now;
                Throttle(GetOrCreate(quota), signal.Reason, wait, now, cfg);
            }
            else
            {
                OpenQuota(GetOrCreate(quota), worker, signal.Reason, signal.ResetsAt, signal.RetryAfter, now, cfg);
                Persist(now);
            }
        }
    }

    /// <summary>
    /// Opens the quota circuit until the window renews: the reset the signal names, else the nearest 5h/7d reset the
    /// provider reported, else the fatal cooldown. Never longer than <c>QuotaKnownResetMaxSeconds</c> when the reset is
    /// known (explicit resetsAt/retryAfter or reliable telemetry) and <c>QuotaExhaustedMaxSeconds</c> otherwise.
    /// </summary>
    private void OpenQuota(
        Circuit circuit, string worker, string reason, DateTimeOffset? resetsAt, TimeSpan? retryAfter,
        DateTimeOffset now, CircuitBreakerOptions cfg)
    {
        circuit.State = StateOf(circuit, now);
        circuit.ConsecutiveFailures++;
        circuit.LastReason = reason;
        circuit.LastFailureAt = now;
        Count(circuit, failed: true, now, cfg);

        var explicitReset = (resetsAt is { } at && at > now ? at - now : (TimeSpan?)null) ?? retryAfter;
        var nearest = explicitReset is null ? NearestReset(worker, now) : null;
        var known = explicitReset ?? nearest;
        // An empty balance does not come back by itself as a window does: the worker stays out for much longer, and
        // longer each time a probe finds the account still empty.
        var emptyAccount = known is null && WorkerFailures.SaysOutOfCredit(reason);
        var wait = known ?? (emptyAccount
            ? TimeSpan.FromSeconds(Math.Max(1, cfg.OutOfCreditCooldownSeconds) * Math.Pow(2, Math.Min(circuit.ConsecutiveOpens, 2)))
            : Ceiling(cfg));
        var max = emptyAccount
            ? TimeSpan.FromSeconds(Math.Max(1, cfg.OutOfCreditCooldownSeconds) * 4d)
            : TimeSpan.FromSeconds(Math.Max(1, known is not null
                ? Math.Max(cfg.QuotaKnownResetMaxSeconds, cfg.QuotaExhaustedMaxSeconds)
                : cfg.QuotaExhaustedMaxSeconds));
        var until = now + (wait < max ? wait : max);
        if (!(circuit.BlockedUntil >= until))
            circuit.BlockedUntil = until;

        circuit.State = CircuitState.Open;
        circuit.Fatal = true;
        circuit.ConsecutiveOpens++;
        circuit.HalfOpenSuccesses = 0;
    }

    /// <summary>The closest future reset (5h or 7d) of the worker's quota source, from the live telemetry.</summary>
    private TimeSpan? NearestReset(string worker, DateTimeOffset now)
    {
        var source = WorkerDefaults.Resolve(worker, _options?.Value ?? new CapatazOptions()).QuotaSource;
        if (_telemetry is null || source is null || _telemetry.Latest(source) is not { } snapshot)
            return null;

        TimeSpan? best = null;
        foreach (var reset in new[] { snapshot.FiveHourResetsAt, snapshot.SevenDayResetsAt })
        {
            if (reset is { } at && at > now && (best is null || at - now < best))
                best = at - now;
        }
        return best;
    }

    /// <summary>
    /// Fatal provider/account failures (empty balance, bad key, unauthorized, missing CLI) open the circuit on the very first failure.
    /// </summary>
    public static bool IsImmediateFailure(string? reason) =>
        FailureClassifier.Classify(reason).Class is FailureClass.ProviderAuthOrBilling or FailureClass.QuotaExhausted;

    /// <summary>True when the failure reflects provider/runner health (timeout, rate limit, auth, quota, crash).</summary>
    public static bool IsHealthFailure(string? reason, bool timedOut) =>
        FailureClassifier.PunishesHealth(FailureClassifier.Classify(reason, timedOut).Class);

    private (string Execution, string Quota) Keys(string worker, string? model)
    {
        var entry = WorkerDefaults.Resolve(worker, _options?.Value ?? new CapatazOptions());
        return ($"w:{worker}|m:{model ?? "*"}", $"q:{QuotaAccount.Key(entry, worker)}");
    }

    private Circuit? Find(string key) => _circuits.GetValueOrDefault(key);

    private Circuit GetOrCreate(string key)
    {
        if (!_circuits.TryGetValue(key, out var circuit))
            _circuits[key] = circuit = new Circuit();
        return circuit;
    }

    private static bool IsFree(Circuit? circuit, DateTimeOffset now) =>
        circuit is null || (!(circuit.BlockedUntil > now) && !(circuit.ProbeUntil > now));

    /// <summary>An opening whose cooldown is over is half-open, whether or not someone has acquired it.</summary>
    private static CircuitState StateOf(Circuit circuit, DateTimeOffset now) =>
        circuit.State == CircuitState.Open && !(circuit.BlockedUntil > now) ? CircuitState.HalfOpen : circuit.State;

    private static TimeSpan Ceiling(CircuitBreakerOptions cfg) => TimeSpan.FromSeconds(Math.Max(1, cfg.FatalCooldownSeconds));

    /// <summary>True when an auth/billing opening was closed, so the store is out of date.</summary>
    private static bool Succeed(Circuit circuit, DateTimeOffset now, CircuitBreakerOptions cfg)
    {
        circuit.State = StateOf(circuit, now);
        circuit.ProbeUntil = null;
        circuit.ConsecutiveFailures = 0;
        Count(circuit, failed: false, now, cfg);

        var blocked = circuit.BlockedUntil > now;
        var wasFatal = false;
        if (circuit.State == CircuitState.HalfOpen)
        {
            if (++circuit.HalfOpenSuccesses < Math.Max(1, cfg.HalfOpenSuccessesToClose))
                return false;
            wasFatal = circuit.Fatal;
            circuit.State = CircuitState.Closed;
            circuit.Fatal = false;
            circuit.ConsecutiveOpens = 0;
            circuit.HalfOpenSuccesses = 0;
            circuit.Window.Clear();
        }

        // A late success does not lift an opening or a rate-limit block still running.
        if (circuit.State == CircuitState.Closed && !blocked)
        {
            circuit.BlockedUntil = null;
            circuit.LastReason = null;
        }
        return wasFatal;
    }

    /// <summary>A rate limit only blocks for a while: it neither opens the circuit nor counts for the failure rate.</summary>
    private static void Throttle(
        Circuit circuit, string reason, TimeSpan? retryAfter, DateTimeOffset now, CircuitBreakerOptions cfg)
    {
        circuit.State = StateOf(circuit, now);
        circuit.LastReason = reason;
        circuit.LastFailureAt = now;

        var wait = retryAfter ?? TimeSpan.FromSeconds(Math.Max(1, cfg.RateLimitDefaultSeconds));
        var ceiling = Ceiling(cfg);
        var until = now + (wait < ceiling ? wait : ceiling);
        if (!(circuit.BlockedUntil >= until))
            circuit.BlockedUntil = until;
    }

    private static void Fail(
        Circuit circuit, string reason, TimeSpan? retryAfter, bool fatal, DateTimeOffset now, CircuitBreakerOptions cfg)
    {
        circuit.State = StateOf(circuit, now);
        circuit.ConsecutiveFailures++;
        circuit.LastReason = reason;
        circuit.LastFailureAt = now;
        var (total, failed) = Count(circuit, failed: true, now, cfg);

        // Runs that were already going when it opened do not escalate the backoff.
        if (circuit.State == CircuitState.Open && !fatal)
            return;

        var rateTripped = total >= Math.Max(1, cfg.MinimumRequests) && (double)failed / total >= cfg.FailureRateThreshold;
        if (fatal || circuit.State == CircuitState.HalfOpen || rateTripped
            || circuit.ConsecutiveFailures >= Math.Max(1, cfg.FailureThreshold))
            Trip(circuit, retryAfter, fatal, now, cfg);
    }

    /// <summary>
    /// Shorter than the other fatal failures: the user fixes a login in a minute, and a probe that is still refused
    /// costs no tokens.
    /// </summary>
    private static readonly TimeSpan LoginCooldown = TimeSpan.FromMinutes(5);

    private static void Trip(Circuit circuit, TimeSpan? retryAfter, bool fatal, DateTimeOffset now, CircuitBreakerOptions cfg)
    {
        var ceiling = Ceiling(cfg);
        TimeSpan duration;
        if (fatal)
            duration = WorkerFailures.SaysLoginExpired(circuit.LastReason) && LoginCooldown < ceiling ? LoginCooldown : ceiling;
        else if (retryAfter is { } wait)
            duration = wait;
        else
        {
            var exponential = Math.Max(1, cfg.CooldownSeconds) * Math.Pow(2, Math.Min(circuit.ConsecutiveOpens, 30));
            var jitter = 0.8 + Random.Shared.NextDouble() * 0.4;
            duration = TimeSpan.FromSeconds(Math.Min(exponential * jitter, ceiling.TotalSeconds));
        }

        var until = now + (duration < ceiling ? duration : ceiling);
        if (!(circuit.BlockedUntil >= until))
            circuit.BlockedUntil = until;
        circuit.State = CircuitState.Open;
        circuit.Fatal = fatal;
        circuit.ConsecutiveOpens++;
        circuit.HalfOpenSuccesses = 0;
    }

    /// <summary>Adds the outcome to the current bucket and returns the totals of the window.</summary>
    private static (int Total, int Failed) Count(Circuit circuit, bool failed, DateTimeOffset now, CircuitBreakerOptions cfg)
    {
        var minute = now.UtcTicks / TimeSpan.TicksPerMinute;
        var span = Math.Max(1, (cfg.WindowSeconds + 59) / 60);
        var window = circuit.Window;
        window.RemoveAll(b => b.Minute <= minute - span);

        if (window.Count == 0 || window[^1].Minute != minute)
            window.Add((minute, 0, 0));
        var last = window[^1];
        window[^1] = (minute, last.Total + 1, last.Failed + (failed ? 1 : 0));

        return (window.Sum(b => b.Total), window.Sum(b => b.Failed));
    }

    /// <summary>Called under the lock, so that two saves cannot land out of order.</summary>
    private void Persist(DateTimeOffset now) =>
        _store?.Save(_circuits
            .Where(p => p.Value is { Fatal: true, State: CircuitState.Open } && p.Value.BlockedUntil > now)
            .Select(p => new PersistedOpen(p.Key, p.Value.BlockedUntil!.Value, p.Value.LastReason ?? ""))
            .ToList());
}
