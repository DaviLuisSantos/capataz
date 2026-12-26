using System.Globalization;
using System.Text;
using Capataz.Core.Api;
using Capataz.Core.Workers;

namespace Capataz.Core.Budget;

/// <summary>
/// The usage of every provider and meter, in the order it is listed. It never waits for a network or process read:
/// subscription readers are peeked, API balances and the usual usage of each window are read in the background, and only
/// the budget in the local event store is awaited.
/// A source that fails comes out as an entry with <see cref="UsageEntry.Error"/>; its messages are built here and carry
/// no key, URL or response body.
/// </summary>
public sealed class UsageCatalog
{
    private static readonly TimeSpan DeepSeekCacheFor = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan OpenRouterCacheFor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan NormalCacheFor = TimeSpan.FromMinutes(5);

    // Built by hand: the server runs with invariant globalization, which has no pt-BR culture.
    private static readonly NumberFormatInfo PtBr = new()
    {
        NumberDecimalSeparator = ",",
        NumberGroupSeparator = ".",
        NumberGroupSizes = [3],
    };

    private static readonly Dictionary<string, string> ProviderLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dsh"] = "DeepSeek",
        ["deepseek"] = "DeepSeek",
        ["gemini"] = "Gemini",
        ["codex"] = "Codex",
        ["claude"] = "Claude",
        ["anthropic"] = "Anthropic API",
        ["antigravity"] = "Antigravity",
        ["copilot"] = "Copilot",
        ["opencode"] = "OpenCode",
        ["openrouter"] = "OpenRouter",
    };

    private readonly CapatazOptions _options;
    private readonly IWorkerCatalog _workers;
    private readonly IUsageSource _claude, _codex, _antigravity;
    private readonly IFreeQuotaTracker _freeQuota;
    private readonly IBudgetGuard _budget;
    private readonly UsageMeters _meters;
    private readonly TimeProvider _time;
    private readonly Func<string, string?> _environment;
    private readonly LazyReading<Reading<KeySpendDto>> _openRouterKey;
    private readonly LazyReading<Reading<IReadOnlyList<UsageAmount>>> _deepSeek;
    private readonly QuotaHistory? _history;
    private readonly AnthropicSpend _anthropic;
    private readonly Dictionary<(string Source, string Kind, string Scope), (DateTimeOffset ResetsAt, LazyReading<Normal> Reading)> _normals = [];

    private sealed record Normal(double? Percent);

    /// <summary>The last value of a background read, and the message of the last one when it failed.</summary>
    private sealed record Reading<T>(T? Value, DateTimeOffset? FetchedAt, string? Error) where T : class;

    public UsageCatalog(
        CapatazOptions options,
        IWorkerCatalog workers,
        IUsageSource claude,
        IUsageSource codex,
        IUsageSource antigravity,
        IFreeQuotaTracker freeQuota,
        IBudgetGuard budget,
        UsageMeters meters,
        Func<CancellationToken, Task<KeySpendDto?>> openRouterKey,
        Func<CancellationToken, Task<IReadOnlyList<UsageAmount>?>> deepSeekAmounts,
        TimeProvider time,
        QuotaHistory history,
        AnthropicSpend anthropic,
        Func<string, string?>? environment = null)
    {
        _history = history;
        _anthropic = anthropic;
        _options = options;
        _workers = workers;
        _claude = claude;
        _codex = codex;
        _antigravity = antigravity;
        _freeQuota = freeQuota;
        _budget = budget;
        _meters = meters;
        _time = time;
        _environment = environment ?? Environment.GetEnvironmentVariable;
        _openRouterKey = Lazily(OpenRouterCacheFor, openRouterKey, "Não foi possível ler o limite da chave do OpenRouter.");
        _deepSeek = Lazily(DeepSeekCacheFor, deepSeekAmounts, "Não foi possível ler o saldo do DeepSeek.");
    }

    private LazyReading<Reading<T>> Lazily<T>(TimeSpan cacheFor, Func<CancellationToken, Task<T?>> read, string error)
        where T : class
    {
        // Only touched by the read, and LazyReading runs one read at a time.
        Reading<T>? last = null;
        return new LazyReading<Reading<T>>(_time, cacheFor, async ct =>
        {
            T? value = null;
            try
            {
                value = await read(ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Exception messages may quote the URL or the key: only the fixed message is kept.
            }

            return last = value is not null
                ? new Reading<T>(value, _time.GetUtcNow(), null)
                : new Reading<T>(last?.Value, last?.FetchedAt, error);
        });
    }

    public async Task<IReadOnlyList<UsageEntry>> GetAsync(CancellationToken ct)
    {
        IReadOnlyList<WorkerEntry> workers = [];
        try
        {
            workers = _workers.All.Where(w => w.Enabled).ToList();
        }
        catch (Exception)
        {
            // The readings are still worth listing without their workers.
        }

        var entries = new List<UsageEntry>();
        entries.Add(Guard(() => Claude(workers), () => Empty("claude", "Claude", "Claude", "claude", "subscription")));
        entries.Add(Guard(() => Codex(workers), () => Empty("codex", "Codex", "Codex", "codex", "subscription")));
        entries.AddRange(Antigravity(workers));
        entries.Add(Guard(() => Gemini(workers), () => Empty("gemini", "Gemini", "Gemini", "gemini", "free")));
        entries.Add(Guard(() => OpenRouter(workers), () => Empty("openrouter", "OpenRouter", "OpenRtr", "openrouter", "free")));
        entries.Add(Guard(() => OpenCode(workers), () => Empty("opencode", "OpenCode Free", "OpenCode", "opencode", "free")));
        entries.Add(Guard(() => DeepSeek(workers), () => Empty("deepseek", "DeepSeek", "DeepSeek", "deepseek", "api")));
        entries.Add(Guard(() => AnthropicApi(workers), () => Empty("anthropic", "Anthropic API", "API", "claude", "api")));
        try
        {
            entries.AddRange(_meters.Peek());
        }
        catch (Exception)
        {
            // A broken meter configuration leaves out the meters only.
        }
        entries.AddRange(await MoneyAsync(workers, ct).ConfigureAwait(false));
        return entries;
    }

    private static UsageEntry Guard(Func<UsageEntry> build, Func<UsageEntry> empty)
    {
        try
        {
            return build();
        }
        catch (Exception)
        {
            var entry = empty();
            return entry with { Error = $"Não foi possível ler o uso de {entry.Name}." };
        }
    }

    private static UsageEntry Empty(string id, string name, string shortName, string mark, string kind) => new(
        id, name, shortName, mark, Color: null, kind, Active: false, Checking: false, Blocked: false,
        Windows: [], Balance: null, Breakdown: [], Workers: [], FetchedAt: null, Error: null, Note: null);

    // ---- subscriptions ----

    private UsageEntry Claude(IReadOnlyList<WorkerEntry> workers)
    {
        var status = _claude.Peek();
        // Longest first; among the weekly ones the limit of every model comes before those of one model.
        var windows = (status?.Windows ?? [])
            .OrderBy(w => w.Kind == "week" ? 0 : 1)
            .ThenBy(w => w.Scope is null ? 0 : 1)
            .Select(w => new UsageWindow(
                w.Scope is { Length: > 0 } scope ? $"{WindowLabel(w.Kind)} ({scope})" : WindowLabel(w.Kind),
                w.UsedPercent, w.ResetsAt, w.ResetsAt is null ? w.ResetsText : null, Ring: w.Scope is null,
                NormalPercent: NormalPercent("claude", w)))
            .ToList();
        return Subscription(Empty("claude", "Claude", "Claude", "claude", "subscription"), status, windows, "claude", workers) with
        {
            LoginCommand = status?.LoginRequired == true ? "claude auth login" : null,
        };
    }

    private UsageEntry Codex(IReadOnlyList<WorkerEntry> workers)
    {
        var status = _codex.Peek();
        var windows = (status?.Windows ?? [])
            .OrderBy(w => w.Kind == "secondary" ? 0 : 1)
            .Select(w => new UsageWindow(
                !string.IsNullOrWhiteSpace(w.ResetsText) ? w.ResetsText : w.Kind == "primary" ? "Principal" : "Secundária",
                w.UsedPercent, w.ResetsAt, NormalPercent: NormalPercent("codex", w)))
            .ToList();
        return Subscription(Empty("codex", "Codex", "Codex", "codex", "subscription"), status, windows, "codex", workers);
    }

    /// <summary>The cached value, computed in the background: null until the first computation of this window ends.</summary>
    private double? NormalPercent(string source, ClaudeUsageWindow window)
    {
        if (_history is not { } history || window.ResetsAt is not { } resetsAt)
            return null;

        var key = (source, window.Kind, window.Scope ?? "");
        LazyReading<Normal> reading;
        lock (_normals)
        {
            // A new window starts over, so the value of the previous one is never shown for it.
            if (!_normals.TryGetValue(key, out var cached) || (resetsAt - cached.ResetsAt).Duration() > TimeSpan.FromMinutes(15))
                _normals[key] = cached = (resetsAt, new LazyReading<Normal>(_time, NormalCacheFor, async ct =>
                    new Normal(await history.NormalAsync(source, window.Kind, window.Scope, resetsAt, ct).ConfigureAwait(false))));
            reading = cached.Reading;
        }

        return reading.Peek()?.Percent;
    }

    private UsageEntry Subscription(
        UsageEntry entry, ClaudeUsageStatus? status, IReadOnlyList<UsageWindow> windows, string source,
        IReadOnlyList<WorkerEntry> workers)
    {
        var users = workers.Where(w => Uses(w, source)).Select(w => w.Name).ToList();
        return entry with
        {
            Active = users.Count > 0 || Cited().Any(w => Uses(w, source)),
            Checking = status is null,
            Windows = windows,
            Workers = users,
            FetchedAt = status?.FetchedAt,
            Error = status?.Error,
        };
    }

    private IReadOnlyList<UsageEntry> Antigravity(IReadOnlyList<WorkerEntry> workers)
    {
        const string source = "antigravity";
        var users = workers.Where(w => Uses(w, source)).ToList();
        var cited = Cited().Where(w => Uses(w, source)).ToList();

        ClaudeUsageStatus? status;
        try
        {
            status = _antigravity.Peek();
        }
        catch (Exception)
        {
            return [NoWindows("Não foi possível ler o uso de Antigravity.")];
        }

        if (status is null)
            return [];
        if (status.Windows.Count == 0)
            // Without Antigravity configured there are no windows and no error: nothing to show.
            return status.Error is null ? [] : [NoWindows(status.Error) with { FetchedAt = status.FetchedAt }];

        var scopes = status.Windows.Select(w => w.Scope ?? "").Distinct().ToList();
        return scopes.Select(scope =>
        {
            var gemini = scope.StartsWith("Gemini", StringComparison.Ordinal);
            var windows = status.Windows
                .Where(w => (w.Scope ?? "") == scope)
                .OrderBy(w => w.Kind == "week" ? 0 : 1)
                .Select(w => new UsageWindow(WindowLabel(w.Kind), w.UsedPercent, w.ResetsAt,
                    w.ResetsAt is null ? w.ResetsText : null, NormalPercent: NormalPercent(source, w)))
                .ToList();
            var mine = users.Where(w => InScope(w.QuotaScope, scope, scopes)).Select(w => w.Name).ToList();
            return Empty("agy-" + Slug(scope), $"Antigravity · {scope}", gemini ? "agy Gem" : "agy 3P",
                gemini ? "gemini" : "thirdparty", "subscription") with
            {
                Active = mine.Count > 0 || cited.Any(w => InScope(w.QuotaScope, scope, scopes)),
                Windows = windows,
                Workers = mine,
                FetchedAt = status.FetchedAt,
                Error = status.Error,
            };
        }).ToList();

        UsageEntry NoWindows(string error) => Empty("agy", "Antigravity", "agy", "gemini", "subscription") with
        {
            Active = users.Count > 0 || cited.Count > 0,
            Workers = users.Select(w => w.Name).ToList(),
            Error = error,
        };
    }

    /// <summary>
    /// The comparison of <see cref="Jobs.RouteSignalsProvider"/>: a window belongs to a scope that equals or is contained
    /// in its own; a worker without a scope, or whose scope matches no window, answers to all of them.
    /// </summary>
    private static bool InScope(string? wanted, string scope, IReadOnlyList<string> all)
    {
        if (string.IsNullOrWhiteSpace(wanted))
            return true;
        var text = wanted.Trim();
        bool Matches(string s) => s.Contains(text, StringComparison.OrdinalIgnoreCase);
        return Matches(scope) || !all.Any(Matches);
    }

    private static string WindowLabel(string kind) => kind == "session" ? "5 horas" : "Semana";

    private static bool Uses(WorkerEntry worker, string source) =>
        string.Equals(worker.QuotaSource, source, StringComparison.OrdinalIgnoreCase);

    /// <summary>The providers the lead and the critic are configured with, as catalog entries (enabled or not).</summary>
    private IEnumerable<WorkerEntry> Cited() =>
        new[] { _options.Lead.Provider, _options.Lead.Fallback, _options.Lead.EscalationProvider, _options.Critic.Provider }
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => WorkerDefaults.Resolve(name!.Trim(), _options));

    // ---- free APIs ----

    private UsageEntry Gemini(IReadOnlyList<WorkerEntry> workers)
    {
        var windows = FreeWindows("gemini");
        return Empty("gemini", "Gemini", "Gemini", "gemini", "free") with
        {
            Active = _options.Gemini.Enabled && _options.Gemini.FreeTierOnly && HasKey(_options.Gemini.ApiKeyVariable),
            Windows = windows,
            Workers = workers.Where(w => Uses(w, "gemini")).Select(w => w.Name).ToList(),
            FetchedAt = windows.Count > 0 ? _time.GetUtcNow() : null,
        };
    }

    private UsageEntry OpenRouter(IReadOnlyList<WorkerEntry> workers)
    {
        var active = _options.OpenRouter.Enabled && HasKey(_options.OpenRouter.ApiKeyVariable);
        var reading = active ? _openRouterKey.Peek() : null;
        var windows = new List<UsageWindow>();
        if (reading?.Value is { LimitUsd: { } limit } key && limit > 0)
        {
            var used = key.LimitRemainingUsd is { } remaining ? limit - remaining : key.UsageUsd ?? 0;
            windows.Add(new UsageWindow("Limite da chave", Percent(used, limit), Detail: $"{Usd(used)} de {Usd(limit)}"));
        }
        windows.AddRange(FreeWindows("openrouter"));

        return Empty("openrouter", "OpenRouter", "OpenRtr", "openrouter", "free") with
        {
            Active = active,
            Checking = active && reading is null && windows.Count == 0,
            Windows = windows,
            Workers = workers.Where(w => Uses(w, "openrouter")).Select(w => w.Name).ToList(),
            FetchedAt = reading?.FetchedAt ?? (windows.Count > 0 ? _time.GetUtcNow() : null),
            Error = reading?.Error,
        };
    }

    private UsageEntry OpenCode(IReadOnlyList<WorkerEntry> workers)
    {
        var freeModels = _options.OpenCode.Models
            .Select(m => m?.Trim())
            .Where(OpenCodeWorker.IsOpenCodeFreeModel)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var active = _options.OpenCode.Enabled && freeModels.Count > 0;
        var snapshots = _freeQuota.GetAllSnapshots()
            .Where(s => string.Equals(s.Provider, "opencode", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var whole = snapshots.FirstOrDefault(s => s.Model is null);
        var windows = new List<UsageWindow>();
        string? note = null;

        if (freeModels.Count > 0 && (active || whole is { UsedRequestsToday: > 0 } || whole is { DailyExhausted: true }))
        {
            var exhaustedModels = whole?.DailyExhausted == true
                ? freeModels
                : freeModels.Where(m => snapshots.Any(s => string.Equals(s.Model, m, StringComparison.OrdinalIgnoreCase) && s.DailyExhausted)).ToList();
            var available = Math.Max(0, freeModels.Count - exhaustedModels.Count);
            var usedPercent = Math.Clamp(exhaustedModels.Count * 100.0 / freeModels.Count, 0, 100);
            var usedToday = whole?.UsedRequestsToday ?? 0;
            var utc = _time.GetUtcNow().UtcDateTime;
            var resetsAt = whole?.ResetsAt ?? new DateTimeOffset(new DateTime(utc.Year, utc.Month, utc.Day, 0, 0, 0, DateTimeKind.Utc).AddDays(1));
            var modelsText = freeModels.Count == 1
                ? $"{Count(available)} de 1 modelo livre"
                : $"{Count(available)} de {Count(freeModels.Count)} modelos livres";
            var callsText = usedToday == 1 ? "1 chamada" : $"{Count(usedToday)} chamadas";
            windows.Add(new UsageWindow("Hoje", usedPercent, resetsAt, $"{modelsText} · {callsText}"));
            if (exhaustedModels.Count > 0)
            {
                var shortNames = exhaustedModels.Select(m => m.StartsWith("opencode/", StringComparison.OrdinalIgnoreCase) ? m["opencode/".Length..] : m);
                note = $"Esgotados hoje: {string.Join(", ", shortNames)}";
            }
        }

        return Empty("opencode", "OpenCode Free", "OpenCode", "opencode", "free") with
        {
            Active = active,
            Windows = windows,
            Workers = workers.Where(w => Uses(w, "opencode")).Select(w => w.Name).ToList(),
            FetchedAt = windows.Count > 0 ? _time.GetUtcNow() : null,
            Note = note,
        };
    }

    private IReadOnlyList<UsageWindow> FreeWindows(string provider)
    {
        var snapshots = _freeQuota.GetAllSnapshots()
            .Where(s => string.Equals(s.Provider, provider, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (snapshots.FirstOrDefault(s => s.Model is null && s.DailyRequestLimit is > 0) is { } whole)
            return [Window("Hoje", whole)];

        return snapshots
            .Where(s => s.Model is not null && (s.DailyRequestLimit is > 0 || s.DailyExhausted))
            .Select(s => Window($"Hoje ({s.Model})", s))
            .OrderByDescending(w => w.UsedPercent)
            .ToList();

        static UsageWindow Window(string label, FreeQuotaSnapshot s) => new(
            label, s.DailyExhausted ? 100 : Math.Clamp(s.UsedPercent, 0, 100), s.ResetsAt,
            s.DailyRequestLimit is { } limit ? $"{Count(s.UsedRequestsToday)} de {Count(limit)} pedidos" : null);
    }

    // ---- pay per use ----

    private UsageEntry DeepSeek(IReadOnlyList<WorkerEntry> workers)
    {
        var hasKey = HasKey(_options.Dsh.ApiKeyVariable);
        var users = workers.Where(w => string.Equals(w.Name, "dsh", StringComparison.OrdinalIgnoreCase)).Select(w => w.Name).ToList();
        var reads = hasKey && _options.Dsh.CheckBalance;
        var reading = reads ? _deepSeek.Peek() : null;
        var amounts = (reading?.Value ?? []).OrderByDescending(a => a.Amount).ToList();
        return Empty("deepseek", "DeepSeek", "DeepSeek", "deepseek", "api") with
        {
            Active = users.Count > 0 && hasKey,
            Checking = reads && reading is null,
            Balance = amounts.FirstOrDefault(),
            Breakdown = amounts.Skip(1).ToList(),
            Workers = users,
            FetchedAt = reading?.FetchedAt,
            Error = reading?.Error,
        };
    }

    /// <summary>What the key spent this month, as Capataz counted it, against its limit.</summary>
    private UsageEntry AnthropicApi(IReadOnlyList<WorkerEntry> workers)
    {
        var active = _options.Anthropic.Enabled && HasKey(_options.Anthropic.ApiKeyVariable);
        var entry = Empty("anthropic", "Anthropic API", "API", "claude", "api") with
        {
            Active = active,
            Workers = active ? [AnthropicOptions.ProviderName] : [],
            FetchedAt = active ? _time.GetUtcNow() : null,
        };
        if (!active)
            return entry;
        var spent = _anthropic.SpentUsd;
        return _anthropic.LimitUsd is { } limit
            ? entry with
            {
                Blocked = _anthropic.Refusal is not null,
                Windows = [new UsageWindow("Orçamento do mês", limit > 0 ? Percent(spent, limit) : 100, _anthropic.ResetsAt,
                    $"{Usd(spent)} de {Usd(limit)}")],
            }
            : entry with { Balance = new UsageAmount("Gasto no mês", spent, "USD") };
    }

    private async Task<IReadOnlyList<UsageEntry>> MoneyAsync(IReadOnlyList<WorkerEntry> workers, CancellationToken ct)
    {
        var paid = workers.Where(w => w.Billing == WorkerBilling.Money).Select(w => w.Name).ToList();
        var total = Empty("money", "Total API (pago por uso)", "$", "money", "money") with { Active = true, Workers = paid };

        BudgetStatus status;
        try
        {
            status = await _budget.GetStatusAsync(null, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return paid.Count > 0 ? [total with { Error = "Não foi possível ler o orçamento." }] : [];
        }

        var spending = (status.MoneyByProvider ?? [])
            .GroupBy(p => NormalizeProvider(p.Provider))
            .Select(g => new ProviderSpend(g.Key, g.Sum(p => p.SpentUsd), g.Sum(p => p.Calls)))
            .OrderByDescending(p => p.SpentUsd)
            .ToList();
        if (paid.Count == 0 && spending.Count == 0 && status.MoneySpentUsd <= 0)
            return [];

        var limit = status.MoneyLimitUsd is > 0 ? status.MoneyLimitUsd : null;
        var spent = status.MoneySpentUsd;
        var now = _time.GetUtcNow();
        total = total with
        {
            Blocked = status.MoneyBlocked,
            FetchedAt = now,
            Breakdown = spending.Select(p => new UsageAmount(Label(p.Provider), p.SpentUsd, "USD", p.Calls)).ToList(),
        };
        var entries = new List<UsageEntry>
        {
            limit is { } cap
                ? total with
                {
                    Windows = [new UsageWindow("Orçamento do mês", Percent(spent, cap),
                        Detail: $"{Usd(spent)} de {Usd(cap)}{(status.MoneyBlocked ? " · bloqueado" : "")}")],
                }
                : total with
                {
                    Balance = new UsageAmount("Gasto no mês", spent, "USD"),
                    Note = $"{Usd(spent)} gastos no mês, sem limite definido.",
                },
        };

        var providers = paid.Select(NormalizeProvider).Concat(spending.Select(p => p.Provider)).Distinct().ToList();
        foreach (var provider in providers)
        {
            var own = spending.FirstOrDefault(p => p.Provider == provider) ?? new ProviderSpend(provider, 0, 0);
            var calls = $"{Count(own.Calls)} {(own.Calls == 1 ? "chamada" : "chamadas")}";
            var label = Label(provider);
            // The limit is shared: a provider's own share says nothing about being stopped, the budget block does.
            var entry = Empty("money-" + Slug(provider), $"{label} (pago por uso)", label,
                provider == "gemini" ? "gemini" : "money", "money") with
            {
                Active = true,
                Blocked = status.MoneyBlocked,
                Workers = paid.Where(name => NormalizeProvider(name) == provider).ToList(),
                FetchedAt = now,
                StatsOnly = true,
            };
            entries.Add(limit is { } shared
                ? entry with
                {
                    Windows = [new UsageWindow("Orçamento do mês", Percent(own.SpentUsd, shared),
                        Detail: $"{Usd(own.SpentUsd)} de {Usd(shared)} · {calls}")],
                }
                : entry with
                {
                    Balance = new UsageAmount("Gasto no mês", own.SpentUsd, "USD", own.Calls),
                    Note = $"{Usd(own.SpentUsd)} gastos no mês ({calls}), sem limite definido.",
                });
        }

        return entries;
    }

    // ---- text ----

    private bool HasKey(string? variable) =>
        !string.IsNullOrWhiteSpace(variable) && !string.IsNullOrWhiteSpace(_environment(variable));

    private static double Percent(decimal used, decimal limit) => Math.Clamp((double)used / (double)limit * 100, 0, 100);

    private static string Usd(decimal value) => "US$ " + value.ToString("N2", PtBr);

    private static string Count(int value) => value.ToString("N0", PtBr);

    private static string NormalizeProvider(string name)
    {
        var n = name.Trim().ToLowerInvariant();
        return n switch
        {
            "dsh" => "deepseek",
            "google" => "gemini",
            _ => n,
        };
    }

    private static string Label(string provider) => ProviderLabels.GetValueOrDefault(provider, provider);

    private static string Slug(string text)
    {
        // With invariant globalization Normalize does not decompose accents, so they are mapped by hand.
        const string accented = "áàâãäåéèêëíìîïóòôõöúùûüçñ";
        const string plain = "aaaaaaeeeeiiiiooooouuuucn";
        var slug = new StringBuilder();
        foreach (var raw in text.ToLowerInvariant())
        {
            var i = accented.IndexOf(raw);
            var c = i < 0 ? raw : plain[i];
            if (char.IsAsciiLetterOrDigit(c))
                slug.Append(c);
            else if (slug.Length > 0 && slug[^1] != '-')
                slug.Append('-');
        }

        var result = slug.ToString().TrimEnd('-');
        return result.Length > 0 ? result : "sem-nome";
    }
}
