using System.Globalization;
using System.Text.Json;
using Capataz.Core.Stats;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Budget;

/// <summary>The paced cost weight and the day (UTC, yyyy-MM-dd) it was last brought up to.</summary>
public sealed record PacedLambda(double LambdaPerUsd, string Day);

public interface ILambdaPacer
{
    /// <summary>The bandit's cost weight for today; null when it is not paced (the configured one applies).</summary>
    Task<double?> PacedAsync(CancellationToken ct);
}

/// <summary>
/// Lagrangian pacing of the bandit's cost weight λ (<c>Router.Bandit.Pacing</c>): for each day that ended since the last
/// update, <c>λ ← max(LambdaMinPerUsd, λ + PacingEta · (spent − budget) / budget)</c>, with budget the monthly money limit
/// over the days of that month and spent what the paid workers cost that day. A day over budget makes cost weigh more;
/// a day under it, less. λ starts at <c>LambdaPerUsd</c> and is kept in a small JSON file, so a restart keeps it.
/// Best effort: a missing or damaged file starts again from the configured λ.
/// </summary>
public sealed class LambdaPacer(
    IOptions<CapatazOptions> options,
    IBudgetGuard budget,
    string path,
    TimeProvider time)
    : ILambdaPacer
{
    // A server stopped for long would otherwise read a day at a time back to its last update.
    private const int MaxDaysCaughtUp = 62;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<double?> PacedAsync(CancellationToken ct)
    {
        var o = options.Value;
        var bandit = o.Router.Bandit;
        if (!bandit.Pacing || o.Budget.MonthlyMoneyUsd is not { } monthly || monthly <= 0)
            return null;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var today = UsageCollector.DayStart(_time.GetUtcNow());
            var saved = Load();
            var lambda = saved?.LambdaPerUsd ?? bandit.LambdaPerUsd;
            var day = saved is not null && TryParseDay(saved.Day, out var last) && last <= today ? last : today;
            if (today - day > TimeSpan.FromDays(MaxDaysCaughtUp))
                day = today.AddDays(-MaxDaysCaughtUp);

            for (; day < today; day = day.AddDays(1))
            {
                var spent = (double)await budget.MoneySpentAsync(day, day.AddDays(1), ct).ConfigureAwait(false);
                lambda = Step(lambda, spent, (double)monthly / DateTime.DaysInMonth(day.Year, day.Month),
                    bandit.PacingEta, bandit.LambdaMinPerUsd);
            }

            var current = new PacedLambda(lambda, Format(today));
            if (current != saved)
                Save(current);
            return lambda;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>One day of pacing.</summary>
    public static double Step(double lambda, double spentUsd, double dailyBudgetUsd, double eta, double minimum) =>
        dailyBudgetUsd <= 0 ? lambda : Math.Max(minimum, lambda + eta * (spentUsd - dailyBudgetUsd) / dailyBudgetUsd);

    private static string Format(DateTimeOffset day) => day.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static bool TryParseDay(string? raw, out DateTimeOffset day)
    {
        day = default;
        if (!DateTime.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return false;
        day = new DateTimeOffset(DateTime.SpecifyKind(parsed.Date, DateTimeKind.Utc));
        return true;
    }

    private PacedLambda? Load()
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var saved = JsonSerializer.Deserialize<PacedLambda>(File.ReadAllText(path), CapatazJson.Options);
            return saved is not null && double.IsFinite(saved.LambdaPerUsd) && saved.LambdaPerUsd >= 0 ? saved : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void Save(PacedLambda value)
    {
        try
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
                Directory.CreateDirectory(directory);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, CapatazJson.Options));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Losing it only restarts the pacing from the configured λ.
        }
    }
}
