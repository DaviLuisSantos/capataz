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
public sealed record ClaudeUsageWindow(string Kind, string? Scope, double UsedPercent, DateTimeOffset? ResetsAt, string? ResetsText);

public sealed record ClaudeUsageStatus(IReadOnlyList<ClaudeUsageWindow> Windows, DateTimeOffset FetchedAt, string? Error = null);

/// <summary>
/// Reads the subscription limits with `claude -p "/usage"`, a local command that makes no model call. The answer is
/// cached; a failure keeps the last windows read (<see cref="ClaudeUsageStatus.FetchedAt"/> tells their age).
/// </summary>
public sealed partial class ClaudeUsageReader(Func<CancellationToken, Task<string>> fetch, TimeProvider time)
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private ClaudeUsageStatus? _status;
    private DateTimeOffset _checkedAt;
    private bool _disabled;

    public async Task<ClaudeUsageStatus> GetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = time.GetUtcNow();
            if (_status is not null && (_disabled || now - _checkedAt < CacheFor))
                return _status;

            IReadOnlyList<ClaudeUsageWindow> windows = [];
            string? error;
            try
            {
                // Not the request's token: a closed tab must not turn into a cached failure.
                (windows, error, var billed) = Parse(await fetch(CancellationToken.None).ConfigureAwait(false), now);
                // A `claude` that treats /usage as a prompt would spend quota on every poll: stop asking.
                _disabled = billed;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                error = e.Message;
            }

            _checkedAt = now;
            _status = error is not null && _status is { Windows.Count: > 0 }
                ? _status with { Error = error }
                : new ClaudeUsageStatus(windows, now, error);
            return _status;
        }
        finally
        {
            _gate.Release();
        }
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
                resets));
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
