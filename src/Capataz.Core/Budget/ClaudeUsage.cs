using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Capataz.Core.Processes;
using Capataz.Core.Workers;

namespace Capataz.Core.Budget;

/// <summary>One limit of the Claude subscription: the 5-hour session or a weekly one.</summary>
/// <param name="Kind">"session" (5 hours) or "week".</param>
/// <param name="Scope">Model the weekly limit is restricted to; null for the limit shared by all models.</param>
/// <param name="ResetsAt">Null when <paramref name="ResetsText"/> could not be read as a date.</param>
public sealed record ClaudeUsageWindow(string Kind, string? Scope, double UsedPercent, DateTimeOffset? ResetsAt, string? ResetsText,
    TimeSpan? Duration = null)
{
    /// <summary>The length of a "session" (5 hours) or "week" window; null for any other kind.</summary>
    public static TimeSpan? DurationOf(string kind) =>
        kind == "session" ? TimeSpan.FromHours(5) : kind == "week" ? TimeSpan.FromDays(7) : null;
}

public sealed record ClaudeUsageStatus(IReadOnlyList<ClaudeUsageWindow> Windows, DateTimeOffset FetchedAt, string? Error = null, bool LoginRequired = false);

/// <summary>A cached reading of subscription limits.</summary>
public interface IUsageSource
{
    /// <summary>The last value read (or null), without waiting; an expired one is refreshed in the background.</summary>
    ClaudeUsageStatus? Peek();

    /// <summary>The current value, waiting for the read when none is fresh; a source that cannot wait gives what it has.</summary>
    Task<ClaudeUsageStatus> GetAsync(CancellationToken ct) =>
        Task.FromResult(Peek() ?? new ClaudeUsageStatus([], DateTimeOffset.UtcNow, "no reading"));
}

public static class UsageSources
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15), Recent = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The last value when it is recent; otherwise waits (a bounded time) for a new one, so that a quota is not judged by
    /// a missing or hours-old reading. When the read fails, what there was (possibly null).
    /// </summary>
    public static async Task<ClaudeUsageStatus?> RecentAsync(this IUsageSource source, DateTimeOffset now, CancellationToken ct)
    {
        ClaudeUsageStatus? last = null;
        try
        {
            last = source.Peek();
            if (last is not null && now - last.FetchedAt < Recent)
                return last;
            // WaitAsync, not a cancelled token: a read in flight does not stop for its caller and goes on to fill the cache.
            var read = await source.GetAsync(ct).WaitAsync(Wait, ct).ConfigureAwait(false);
            return source.Peek() ?? read;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return last;
        }
    }
}

/// <summary>
/// The cache of the usage readers: one read at a time, kept for <c>cacheFor</c>; a failure keeps the last windows read.
/// A reading marked <c>Final</c> is never refreshed.
/// </summary>
internal sealed class UsageCache(
    TimeProvider time,
    TimeSpan cacheFor,
    Func<DateTimeOffset, Task<(IReadOnlyList<ClaudeUsageWindow> Windows, string? Error, bool Final)>> read)
{
    private sealed record Entry(ClaudeUsageStatus Status, DateTimeOffset CheckedAt, bool Final);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Entry? _entry;
    private int _refreshing;

    public async Task<ClaudeUsageStatus> GetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = time.GetUtcNow();
            var last = _entry;
            if (last is not null && IsFresh(last, now))
                return last.Status;

            IReadOnlyList<ClaudeUsageWindow> windows = [];
            string? error;
            var final = false;
            try
            {
                (windows, error, final) = await read(now).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                error = e.Message;
            }

            var status = error is not null && last is { Status.Windows.Count: > 0 }
                ? last.Status with { Error = error }
                : new ClaudeUsageStatus(windows, now, error);
            _entry = new Entry(status, now, final);
            return status;
        }
        finally
        {
            _gate.Release();
        }
    }

    public ClaudeUsageStatus? Peek()
    {
        var entry = _entry;
        if ((entry is null || !IsFresh(entry, time.GetUtcNow())) && Interlocked.CompareExchange(ref _refreshing, 1, 0) == 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await GetAsync(CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    Volatile.Write(ref _refreshing, 0);
                }
            });
        }

        return entry?.Status;
    }

    private bool IsFresh(Entry entry, DateTimeOffset now) => entry.Final || now - entry.CheckedAt < cacheFor;
}

/// <summary>
/// Reads the subscription limits with `claude -p "/usage"`, a local command that makes no model call. The answer is
/// cached; a failure keeps the last windows read (<see cref="ClaudeUsageStatus.FetchedAt"/> tells their age).
/// </summary>
public sealed partial class ClaudeUsageReader(
    Func<CancellationToken, Task<string>> fetch,
    TimeProvider time,
    RateLimitTelemetry telemetry,
    Func<CancellationToken, Task<bool?>> loggedIn) : IUsageSource
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);

    // A `claude` that treats /usage as a prompt would spend quota on every poll: a billed answer is final.
    // The fetch does not take the request's token: a closed tab must not turn into a cached failure.
    private UsageCache? _cache;
    private volatile bool _loginRequired;

    private UsageCache Cache => LazyInitializer.EnsureInitialized(ref _cache, () => new UsageCache(time, CacheFor, ReadAsync));

    public async Task<ClaudeUsageStatus> GetAsync(CancellationToken ct) =>
        WithLogin(await Cache.GetAsync(ct).ConfigureAwait(false));

    public ClaudeUsageStatus? Peek() => Overlay(Cache.Peek()) is { } status ? WithLogin(status) : null;

    private ClaudeUsageStatus WithLogin(ClaudeUsageStatus status) =>
        status.LoginRequired == _loginRequired ? status : status with { LoginRequired = _loginRequired };

    /// <summary>One poll. A reading that fails with no window asks whether the login is the reason.</summary>
    private async Task<(IReadOnlyList<ClaudeUsageWindow> Windows, string? Error, bool Billed)> ReadAsync(DateTimeOffset now)
    {
        (IReadOnlyList<ClaudeUsageWindow> Windows, string? Error, bool Billed) reading;
        try
        {
            reading = Parse(await fetch(CancellationToken.None).ConfigureAwait(false), now);
        }
        catch (Exception)
        {
            await CheckLoginAsync().ConfigureAwait(false);
            throw;
        }

        if (reading.Error is not null && reading.Windows.Count == 0)
            await CheckLoginAsync().ConfigureAwait(false);
        else
            _loginRequired = false;
        return reading;
    }

    /// <summary>An answer that cannot be had (null or a failure) leaves the flag as it was.</summary>
    private async Task CheckLoginAsync()
    {
        try
        {
            if (await loggedIn(CancellationToken.None).ConfigureAwait(false) is { } answer)
                _loginRequired = !answer;
        }
        catch (Exception)
        {
            // The error of the reading itself is the one worth showing.
        }
    }

    /// <summary>
    /// The 5h/7d readings the running claude reports are fresher than the last poll: while a snapshot is newer than the
    /// poll, its utilization (a fraction) replaces the percentage of the session and of the week shared by all models.
    /// The reset times stay those of the poll.
    /// </summary>
    private ClaudeUsageStatus? Overlay(ClaudeUsageStatus? status)
    {
        if (status is null || telemetry?.Latest("claude") is not { } snapshot || snapshot.At <= status.FetchedAt)
            return status;

        var changed = false;
        var windows = new List<ClaudeUsageWindow>(status.Windows.Count);
        foreach (var window in status.Windows)
        {
            double? fraction = window.Scope is not null ? null
                : window.Kind == "session" ? snapshot.FiveHourUtilization
                : window.Kind == "week" ? snapshot.SevenDayUtilization
                : null;
            if (fraction is null)
            {
                windows.Add(window);
                continue;
            }
            changed = true;
            windows.Add(window with { UsedPercent = fraction.Value * 100 });
        }
        return changed ? status with { Windows = windows } : status;
    }

    /// <summary>Runs the real command and returns its JSON output.</summary>
    public static async Task<string> RunClaudeAsync(string executable, string workingDirectory, CancellationToken ct)
    {
        var exe = ExecutableResolver.Resolve(executable)
            ?? throw new InvalidOperationException($"Executável '{executable}' não encontrado no PATH.");
        Directory.CreateDirectory(workingDirectory);
        var spec = new ProcessSpec
        {
            FileName = exe,
            Arguments = ["-p", "/usage", "--output-format", "json", "--no-session-persistence", "--safe-mode"],
            WorkingDirectory = workingDirectory,
            StandardInput = "",
            Environment = ClaudeEnvironment.Overrides(),
        };
        var stdout = new StringBuilder();
        var result = await ProcessRunner.RunAsync(
            spec,
            line =>
            {
                if (line.Stream == OutputStream.StdOut) stdout.AppendLine(line.Text);
                return ValueTask.CompletedTask;
            },
            TimeSpan.FromSeconds(60),
            ct).ConfigureAwait(false);
        if (result.TimedOut) throw new InvalidOperationException("O claude demorou demais para responder o uso.");
        return stdout.ToString();
    }

    /// <summary>Reads the JSON of `claude -p "/usage" --output-format json`. <c>Billed</c>: the call reached a model.</summary>
    public static (IReadOnlyList<ClaudeUsageWindow> Windows, string? Error, bool Billed) Parse(string output, DateTimeOffset now)
    {
        string text;
        try
        {
            var json = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('{')) ?? output;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("num_turns", out var turns) && turns.TryGetInt32(out var n) && n > 0)
                return ([], "Esta versão do claude não tem o comando /usage no modo -p.", true);
            text = root.TryGetProperty("result", out var r) ? r.GetString() ?? "" : "";
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return ([], "O claude não respondeu o uso em JSON.", false);
        }

        var windows = new List<ClaudeUsageWindow>();
        foreach (Match m in WindowLine().Matches(text))
        {
            var session = m.Groups["session"].Success;
            var scope = m.Groups["scope"].Value.Trim();
            var resets = m.Groups["resets"].Success ? m.Groups["resets"].Value.Trim() : null;
            windows.Add(new ClaudeUsageWindow(
                session ? "session" : "week",
                session || scope.Length == 0 || scope.Equals("all models", StringComparison.OrdinalIgnoreCase) ? null : scope,
                double.Parse(m.Groups["used"].Value, CultureInfo.InvariantCulture),
                ParseReset(resets, now),
                resets,
                ClaudeUsageWindow.DurationOf(session ? "session" : "week")));
        }
        return windows.Count > 0
            ? (windows, null, false)
            : ([], "O claude não informou os limites (a conta usa assinatura?).", false);
    }

    /// <summary>Reads "Nov 25, 4:30pm (America/Sao_Paulo)" or "4pm (…)"; the year (or day) is the next one to come.</summary>
    private static DateTimeOffset? ParseReset(string? text, DateTimeOffset now)
    {
        if (text is null || ResetDate().Match(text) is not { Success: true } m) return null;
        // The server runs with invariant globalization, which cannot resolve IANA names on Windows. `claude` prints this
        // machine's zone, so the local one is the same.
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(m.Groups["zone"].Value, out var zone)) zone = TimeZoneInfo.Local;

        var clock = m.Groups["clock"].Value.ToUpperInvariant();
        if (!DateTime.TryParseExact(clock, ["h:mmtt", "htt"], CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var hour))
            return null;

        var local = TimeZoneInfo.ConvertTime(now, zone).DateTime;
        DateTime value;
        if (m.Groups["date"].Success)
        {
            if (!DateTime.TryParseExact($"{m.Groups["date"].Value} {local.Year}", "MMM d yyyy",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return null;
            value = date + hour.TimeOfDay;
            if (value < local.AddDays(-1)) value = value.AddYears(1);
        }
        else
        {
            value = local.Date + hour.TimeOfDay;
            if (value < local) value = value.AddDays(1);
        }
        return new DateTimeOffset(value, zone.GetUtcOffset(value));
    }

    [GeneratedRegex(@"^Current (?:(?<session>session)|week(?: \((?<scope>[^)]*)\))?): (?<used>\d+(?:\.\d+)?)% used(?:\W+resets (?<resets>[^\r\n]+))?",
        RegexOptions.Multiline)]
    private static partial Regex WindowLine();

    [GeneratedRegex(@"^(?:(?<date>[A-Z][a-z]{2} \d{1,2})(?:,| at) )?(?<clock>\d{1,2}(?::\d{2})?[ap]m) \((?<zone>[^)]+)\)")]
    private static partial Regex ResetDate();
}
