using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Budget;

/// <summary>One free-tier attempt, persisted in the stream "free-quota".</summary>
public sealed record FreeQuotaUsageEvent(
    string Provider,
    string? Model,
    long InputTokens,
    bool RateLimited,
    bool DailyExhausted,
    DateTimeOffset OccurredAt,
    DateTimeOffset? CooldownUntil = null);

/// <summary>
/// Thread-safe in-memory RPM/TPM/RPD counters for the free APIs, persisted as <see cref="EventTypes.FreeQuotaUsage"/>
/// events in the stream "free-quota" (no EF migration) so today's usage survives a server restart. Daily windows reset
/// at 00:00 America/Los_Angeles for Gemini AI Studio and at 00:00 UTC for every other provider.
/// </summary>
public sealed class FreeQuotaTracker(
    IOptions<CapatazOptions> options,
    IEventStore store,
    TimeProvider time) : IFreeQuotaTracker
{
    public const string StreamId = "free-quota";

    private readonly CapatazOptions _options = options.Value;
    private readonly IEventStore? _store = store;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, ProviderState> _providers = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded;

    private sealed class ProviderState
    {
        public string Provider = "";
        public string? Model;
        public int UsedToday;
        public int? DailyLimit;
        public int? RequestsPerMinuteLimit;
        public int? TokensPerMinuteLimit;
        public bool DailyExhausted;
        public DateTimeOffset? CooldownUntil;
        public DateTimeOffset ResetsAt;
        public string DayKey = "";
        public readonly List<MinuteEntry> Minute = [];

        /// <summary>Requests that took their slot with TryStart and were not recorded yet, by model.</summary>
        public readonly Dictionary<string, int> Started = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, int> ModelUsedToday = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, bool> ModelExhausted = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, DateTimeOffset?> ModelCooldown = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>One request of the last minute; Open while its answer, and so its real tokens, is not known.</summary>
    private sealed class MinuteEntry(DateTimeOffset at, string? model, long tokens, bool open)
    {
        public DateTimeOffset At => at;
        public string? Model => model;
        public long Tokens = tokens;
        public bool Open = open;
    }

    public FreeQuotaGateResult CanAccept(string provider, string? model = null, long estimatedInputTokens = 0) =>
        Gate(provider, model, estimatedInputTokens, take: false);

    public FreeQuotaGateResult TryStart(string provider, string? model = null, long estimatedInputTokens = 0) =>
        Gate(provider, model, estimatedInputTokens, take: true);

    private FreeQuotaGateResult Gate(string provider, string? model, long estimatedInputTokens, bool take)
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            var now = _time.GetUtcNow();
            var state = GetOrCreateLocked(provider, model, now);
            RollDayLocked(state, now);

            if (state.DailyExhausted
                || (model is not null && ModelExhaustedLocked(state, model))
                || (model is null && state.DailyExhausted))
                return new FreeQuotaGateResult(false, $"{state.Provider} daily free quota exhausted", state.ResetsAt);
            var pending = IsGemini(state) && model is not null
                ? state.Started.GetValueOrDefault(model)
                : state.Started.Values.Sum();
            // The daily limit of an OpenAiCompatible entry is of the account: every model's requests count against it.
            var used = _options.OpenAiCompatible.ContainsKey(state.Provider) ? state.UsedToday : ModelUsedLocked(state, model);
            if ((long)used + pending >= (EffectiveDailyLimitLocked(state, model) ?? int.MaxValue))
                return new FreeQuotaGateResult(false, $"{state.Provider} daily free limit reached", state.ResetsAt);
            // Provider-wide cooldown blocks every model (and bare-provider checks);
            // a per-model cooldown blocks only that model.
            if (state.CooldownUntil is { } cooldown && cooldown > now)
                return new FreeQuotaGateResult(false, $"{state.Provider} free quota cooldown", cooldown);
            if (model is not null && state.ModelCooldown.TryGetValue(model, out var mc) && mc is { } mcd && mcd > now)
                return new FreeQuotaGateResult(false, $"{state.Provider} free quota cooldown", mcd);

            PruneMinuteLocked(state, now);
            var window = MinuteLocked(state, model).ToList();
            var (rpmLimit, tpmLimit) = MinuteLimitsLocked(state, model);
            // Each model of Gemini has a window of its own, so without a model there is none to be full.
            var windowed = model is not null || !IsGemini(state);
            if (windowed && rpmLimit is { } rpm && window.Count >= rpm)
                return new FreeQuotaGateResult(false, $"{state.Provider} free requests-per-minute limit reached",
                    window[window.Count - rpm].At + MinuteWindow, Paced: true);
            var estimated = Math.Max(0, estimatedInputTokens);
            var tokens = window.Sum(e => e.Tokens);
            if (windowed && tpmLimit is { } tpm && tokens > 0 && tokens + estimated > tpm)
            {
                // Back when enough of the oldest requests have left the window.
                var leaves = window[^1].At;
                foreach (var entry in window)
                {
                    tokens -= entry.Tokens;
                    if (tokens > 0 && tokens + estimated > tpm)
                        continue;
                    leaves = entry.At;
                    break;
                }
                return new FreeQuotaGateResult(false, $"{state.Provider} free tokens-per-minute limit reached",
                    leaves + MinuteWindow, Paced: true);
            }

            if (take)
            {
                state.Minute.Add(new MinuteEntry(now, model, estimated, open: true));
                state.Started[model ?? ""] = state.Started.GetValueOrDefault(model ?? "") + 1;
            }
            return new FreeQuotaGateResult(true, null, null);
        }
    }

    public void RecordAttempt(string provider, string? model, long inputTokens, bool rateLimited, bool dailyExhausted, int? cooldownSeconds = null)
    {
        FreeQuotaUsageEvent evt;
        lock (_gate)
        {
            EnsureLoadedLocked();
            var now = _time.GetUtcNow();
            var state = GetOrCreateLocked(provider, model, now);
            RollDayLocked(state, now);
            ApplyLocked(state, model, Math.Max(0, inputTokens), rateLimited, dailyExhausted,
                cooldownSeconds is { } secs ? now.AddSeconds(secs) : null, now);
            evt = new FreeQuotaUsageEvent(state.Provider, model, Math.Max(0, inputTokens), rateLimited, dailyExhausted, now,
                cooldownSeconds is { } s ? now.AddSeconds(s) : null);
        }

        Persist(evt);
    }

    public void SyncProviderDailyUsage(string provider, int usedRequestsToday, int? dailyLimit = null)
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            var now = _time.GetUtcNow();
            var state = GetOrCreateLocked(provider, null, now);
            RollDayLocked(state, now);
            state.UsedToday = Math.Max(state.UsedToday, Math.Max(0, usedRequestsToday));
            if (dailyLimit is { } limit)
                state.DailyLimit = limit;
            if (state.DailyLimit is { } dl && state.UsedToday >= dl)
                state.DailyExhausted = true;
        }
    }

    // A local refusal is not a provider request. Give back only an open slot.
    public void ReleaseUnsent(string provider, string model)
    {
        lock (_gate)
        {
            if (!_providers.TryGetValue(provider, out var state) || state.Started.GetValueOrDefault(model) == 0)
                return;
            state.Started[model]--;
            var last = state.Minute.FindLastIndex(entry => entry.Open && SameModel(entry.Model, model));
            if (last >= 0)
                state.Minute.RemoveAt(last);
        }
    }

    public FreeQuotaSnapshot GetSnapshot(string provider, string? model = null)
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            var now = _time.GetUtcNow();
            var state = GetOrCreateLocked(provider, model, now);
            RollDayLocked(state, now);
            return BuildSnapshotLocked(state, model, now);
        }
    }

    public IReadOnlyList<FreeQuotaSnapshot> GetAllSnapshots()
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            var now = _time.GetUtcNow();
            var snapshots = new List<FreeQuotaSnapshot>();
            foreach (var state in _providers.Values.OrderBy(s => s.Provider, StringComparer.OrdinalIgnoreCase))
            {
                RollDayLocked(state, now);
                // Aggregate (model==null): provider totals for today, then each known model once.
                snapshots.Add(BuildSnapshotLocked(state, null, now));
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "" };
                foreach (var model in state.ModelUsedToday.Keys.OrderBy(m => m, StringComparer.OrdinalIgnoreCase))
                {
                    if (seen.Add(model))
                        snapshots.Add(BuildSnapshotLocked(state, model, now));
                }
                foreach (var model in state.ModelExhausted.Keys.OrderBy(m => m, StringComparer.OrdinalIgnoreCase))
                {
                    if (seen.Add(model))
                        snapshots.Add(BuildSnapshotLocked(state, model, now));
                }
                foreach (var model in state.ModelCooldown.Keys.OrderBy(m => m, StringComparer.OrdinalIgnoreCase))
                {
                    if (seen.Add(model))
                        snapshots.Add(BuildSnapshotLocked(state, model, now));
                }
            }
            return snapshots;
        }
    }

    private void ApplyLocked(ProviderState state, string? model, long inputTokens, bool rateLimited, bool dailyExhausted,
        DateTimeOffset? cooldownUntil, DateTimeOffset now)
    {
        state.UsedToday++;
        if (state.Started.GetValueOrDefault(model ?? "") is > 0 and var started)
        {
            // Its slot was taken when it was sent; an answer slower than a minute finds it already out of the window.
            state.Started[model ?? ""] = started - 1;
            if (MinuteLocked(state, model).FirstOrDefault(e => e.Open && SameModel(e.Model, model)) is { } sent)
            {
                sent.Open = false;
                sent.Tokens = Math.Max(sent.Tokens, inputTokens);
            }
        }
        else
        {
            state.Minute.Add(new MinuteEntry(now, model, inputTokens, open: false));
        }
        if (!string.IsNullOrWhiteSpace(model))
        {
            state.ModelUsedToday[model] = state.ModelUsedToday.GetValueOrDefault(model) + 1;
            if (dailyExhausted)
                state.ModelExhausted[model] = true;
            if (dailyExhausted && IsOpenCode(state) && now + Workers.OpenCodeWorker.FreeAllowanceRetry is var retry && retry < state.ResetsAt)
                state.ResetsAt = retry;
            if (cooldownUntil is { } cd)
                state.ModelCooldown[model] = cd;
        }
        var isGemini = string.Equals(state.Provider, "gemini", StringComparison.OrdinalIgnoreCase);
        var isOpenRouter = string.Equals(state.Provider, "openrouter", StringComparison.OrdinalIgnoreCase);
        var isOpenCode = IsOpenCode(state);
        var hasModel = !string.IsNullOrWhiteSpace(model);
        // OpenRouter's and OpenCode's daily 429 is not the end of every free model: some keep answering after it,
        // so each model is out on its own and the provider only when all of the list are.
        var perModel = isGemini || isOpenRouter || isOpenCode;
        if (dailyExhausted && hasModel && perModel
            && (isGemini || (isOpenRouter && !AllOpenRouterFreeModelsOutLocked(state)) || (isOpenCode && !AllOpenCodeFreeModelsOutLocked(state))))
        {
            // Only this model is out (ModelExhausted already set above): the others stay usable.
        }
        else if (dailyExhausted)
        {
            state.DailyExhausted = true;
            state.CooldownUntil = state.ResetsAt;
        }
        else if (!hasModel && cooldownUntil is { } until && (state.CooldownUntil is null || until > state.CooldownUntil))
        {
            state.CooldownUntil = until;
        }
        if (state.DailyLimit is { } limit && state.UsedToday >= limit)
        {
            // Account-level cap: for OpenRouter/provider checks this is a provider
            // exhaustion; for Gemini, per-model counters gate via EffectiveDailyLimit.
            if (isOpenRouter || !perModel || !hasModel)
                state.DailyExhausted = true;
            else if (hasModel && state.ModelUsedToday.GetValueOrDefault(model!) >= limit)
                state.ModelExhausted[model!] = true;
        }
    }

    private bool AllOpenRouterFreeModelsOutLocked(ProviderState state)
    {
        var free = _options.OpenRouter.Models.Where(Workers.OpenRouterLimits.IsFreeModel).ToList();
        return free.Count > 0 && free.All(m => state.ModelExhausted.GetValueOrDefault(m.Trim()));
    }

    private bool AllOpenCodeFreeModelsOutLocked(ProviderState state)
    {
        var free = _options.OpenCode.Models.Where(Workers.OpenCodeWorker.IsOpenCodeFreeModel).ToList();
        return free.Count > 0 && free.All(m => state.ModelExhausted.GetValueOrDefault(m.Trim()));
    }

    private FreeQuotaSnapshot BuildSnapshotLocked(ProviderState state, string? model, DateTimeOffset now)
    {
        PruneMinuteLocked(state, now);
        var window = MinuteLocked(state, model).ToList();
        var (rpm, tpm) = MinuteLimitsLocked(state, model);
        var used = ModelUsedLocked(state, model);
        var limit = EffectiveDailyLimitLocked(state, model);
        var exhausted = ModelExhaustedLocked(state, model)
            || (limit is { } l && used >= l);
        var usedPercent = limit is { } dl && dl > 0 ? Math.Min(100.0, used * 100.0 / dl) : 0.0;
        DateTimeOffset? cooldown = null;
        if (state.CooldownUntil is { } pc && pc > now)
            cooldown = pc;
        if (model is not null && state.ModelCooldown.TryGetValue(model, out var mc) && mc is { } mcd && mcd > now
            && (cooldown is null || mcd > cooldown))
            cooldown = mcd;
        if (exhausted)
            cooldown = state.ResetsAt;
        return new FreeQuotaSnapshot(state.Provider, model, used, limit, window.Count,
            rpm, window.Sum(e => e.Tokens), tpm, usedPercent, exhausted, cooldown, state.ResetsAt);
    }

    private static readonly TimeSpan MinuteWindow = TimeSpan.FromSeconds(60);

    private static bool IsGemini(ProviderState state) =>
        string.Equals(state.Provider, "gemini", StringComparison.OrdinalIgnoreCase);

    private static bool SameModel(string? a, string? b) => string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The requests that share the minute with <paramref name="model"/>, oldest first: Gemini limits each model apart, while
    /// OpenRouter limits the account over all of its free models.
    /// </summary>
    private static IEnumerable<MinuteEntry> MinuteLocked(ProviderState state, string? model) =>
        model is not null && IsGemini(state) ? state.Minute.Where(e => SameModel(e.Model, model)) : state.Minute;

    private (int? Requests, int? Tokens) MinuteLimitsLocked(ProviderState state, string? model) =>
        model is not null && IsGemini(state) && GeminiLimitFor(model) is { } own
            ? (own.RequestsPerMinute, own.TokensPerMinute)
            : (state.RequestsPerMinuteLimit, state.TokensPerMinuteLimit);

    private void PruneMinuteLocked(ProviderState state, DateTimeOffset now)
    {
        var cutoff = now - MinuteWindow;
        state.Minute.RemoveAll(e => e.At <= cutoff);
    }

    private int ModelUsedLocked(ProviderState state, string? model) =>
        IsGemini(state) && model is not null ? state.ModelUsedToday.GetValueOrDefault(model)
            : model is not null && state.ModelUsedToday.TryGetValue(model, out var used) ? used : state.UsedToday;

    private bool ModelExhaustedLocked(ProviderState state, string? model)
    {
        if (model is not null)
            return state.ModelExhausted.TryGetValue(model, out var exhausted) && exhausted;
        return state.DailyExhausted;
    }

    private int? EffectiveDailyLimitLocked(ProviderState state, string? model)
    {
        if (string.Equals(state.Provider, "gemini", StringComparison.OrdinalIgnoreCase) && model is not null)
            return GeminiLimitFor(model)?.RequestsPerDay ?? state.DailyLimit;
        return state.DailyLimit;
    }

    private GeminiFreeLimitOptions? GeminiLimitFor(string model)
    {
        var limits = _options.Gemini.FreeLimits;
        if (limits.TryGetValue(model, out var exact))
            return exact;
        string? bestKey = null;
        foreach (var key in limits.Keys)
        {
            if (!string.IsNullOrWhiteSpace(key) && model.StartsWith(key.Trim(), StringComparison.OrdinalIgnoreCase)
                && (bestKey is null || key.Length > bestKey.Length))
                bestKey = key;
        }
        return bestKey is not null ? limits[bestKey] : null;
    }

    private ProviderState GetOrCreateLocked(string provider, string? model, DateTimeOffset now)
    {
        var name = string.IsNullOrWhiteSpace(provider) ? "unknown" : provider.Trim();
        if (!_providers.TryGetValue(name, out var state))
        {
            state = new ProviderState
            {
                Provider = name,
                ResetsAt = NextReset(name, now),
                DayKey = DayKey(name, now),
            };
            ApplyDefaultsLocked(state);
            _providers[name] = state;
        }
        if (state.Model is null && model is not null)
            state.Model = model;
        return state;
    }

    private void ApplyDefaultsLocked(ProviderState state)
    {
        if (string.Equals(state.Provider, "openrouter", StringComparison.OrdinalIgnoreCase))
        {
            state.DailyLimit = _options.OpenRouter.DailyFreeLimit > 0 ? _options.OpenRouter.DailyFreeLimit : 50;
            state.RequestsPerMinuteLimit = _options.OpenRouter.MaxRequestsPerMinute > 0 ? _options.OpenRouter.MaxRequestsPerMinute : 20;
        }
        else if (string.Equals(state.Provider, "gemini", StringComparison.OrdinalIgnoreCase))
        {
            var fallback = new GeminiFreeLimitOptions();
            state.DailyLimit = fallback.RequestsPerDay;
            state.RequestsPerMinuteLimit = fallback.RequestsPerMinute;
            state.TokensPerMinuteLimit = fallback.TokensPerMinute;
        }
        else if (_options.OpenAiCompatible.TryGetValue(state.Provider, out var compatible))
        {
            state.DailyLimit = compatible.DailyRequestLimit is > 0 ? compatible.DailyRequestLimit : null;
            state.RequestsPerMinuteLimit = compatible.MaxRequestsPerMinute > 0 ? compatible.MaxRequestsPerMinute : null;
        }
    }

    private void RollDayLocked(ProviderState state, DateTimeOffset now)
    {
        var key = DayKey(state.Provider, now);
        if (string.Equals(key, state.DayKey, StringComparison.Ordinal))
        {
            // OpenCode's allowance is not of the day: its models may be tried again before the day ends.
            if (IsOpenCode(state) && now >= state.ResetsAt)
            {
                state.ResetsAt = NextReset(state.Provider, now);
                state.DailyExhausted = false;
                state.CooldownUntil = null;
                state.ModelExhausted.Clear();
            }
            return;
        }
        state.DayKey = key;
        state.ResetsAt = NextReset(state.Provider, now);
        state.UsedToday = 0;
        state.DailyExhausted = false;
        state.CooldownUntil = null;
        state.Started.Clear();
        state.ModelUsedToday.Clear();
        state.ModelExhausted.Clear();
        state.ModelCooldown.Clear();
        state.Minute.Clear();
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded || _store is null)
        {
            _loaded = true;
            return;
        }
        _loaded = true;
        try
        {
            var now = _time.GetUtcNow();
            var events = _store.ReadAsync(StreamId).GetAwaiter().GetResult();
            foreach (var e in events)
            {
                if (!string.Equals(e.Type, EventTypes.FreeQuotaUsage, StringComparison.Ordinal))
                    continue;
                FreeQuotaUsageEvent? evt;
                try { evt = e.GetPayload<FreeQuotaUsageEvent>(); }
                catch (Exception) { continue; }
                if (evt is null)
                    continue;
                var state = GetOrCreateLocked(evt.Provider, evt.Model, now);
                RollDayLocked(state, now);
                if (!string.Equals(DayKey(state.Provider, evt.OccurredAt), state.DayKey, StringComparison.Ordinal))
                    continue;
                ApplyLocked(state, evt.Model, Math.Max(0, evt.InputTokens), evt.RateLimited, evt.DailyExhausted, evt.CooldownUntil, evt.OccurredAt);
            }
        }
        catch (Exception)
        {
            // History is best-effort: counters restart from zero rather than failing the caller.
        }
    }

    private void Persist(FreeQuotaUsageEvent evt)
    {
        if (_store is null)
            return;
        try
        {
            _store.AppendAsync(StreamId, EventTypes.FreeQuotaUsage, evt).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // Following QuotaLog: a lost history write never fails the caller.
        }
    }

    internal static string DayKey(string provider, DateTimeOffset at) =>
        string.Equals(provider, "gemini", StringComparison.OrdinalIgnoreCase)
            ? TimeZoneInfo.ConvertTime(at, ResolvePacificTimeZone()).ToString("yyyy-MM-dd")
            : at.UtcDateTime.ToString("yyyy-MM-dd");

    private static bool IsOpenCode(ProviderState state) => string.Equals(state.Provider, "opencode", StringComparison.OrdinalIgnoreCase);

    internal static DateTimeOffset NextReset(string provider, DateTimeOffset now)
    {
        if (string.Equals(provider, "gemini", StringComparison.OrdinalIgnoreCase))
        {
            var tz = ResolvePacificTimeZone();
            var local = TimeZoneInfo.ConvertTime(now, tz);
            var nextLocal = new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, local.Offset).AddDays(1);
            return new DateTimeOffset(nextLocal.DateTime, tz.GetUtcOffset(nextLocal.DateTime)).ToUniversalTime();
        }
        var utc = now.UtcDateTime;
        return new DateTimeOffset(new DateTime(utc.Year, utc.Month, utc.Day, 0, 0, 0, DateTimeKind.Utc).AddDays(1));
    }

    private static TimeZoneInfo ResolvePacificTimeZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time"); }
    }
}
