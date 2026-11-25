using System.Globalization;
using Capataz.Core.Budget;
using Capataz.Core.Stats;

namespace Capataz.Server;

public static class StatsEndpoints
{
    public static IEndpointRouteBuilder MapStatsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/stats", GetStatsAsync);
        app.MapGet("/budget", GetBudgetAsync);
        app.MapGet("/claude/usage", GetClaudeUsageAsync);
        app.MapGet("/codex/usage", GetCodexUsageAsync);
        return app;
    }

    private static async Task<IResult> GetStatsAsync(string? from, string? to, IStatsService stats, TimeProvider time, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var monthStart = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);

        if (!TryParse(from, monthStart, out var start))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["from"] = ["Not a valid ISO 8601 date."] });
        if (!TryParse(to, monthStart.AddMonths(1), out var end))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["to"] = ["Not a valid ISO 8601 date."] });
        if (end <= start)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["to"] = ["'to' must be after 'from'."] });

        return Results.Ok(await stats.GetAsync(start, end, ct));
    }

    private static async Task<IResult> GetBudgetAsync(IBudgetGuard guard, CancellationToken ct) =>
        Results.Ok(await guard.GetStatusAsync(null, ct));

    private static async Task<IResult> GetClaudeUsageAsync(ClaudeUsageReader usage, CancellationToken ct) =>
        Results.Ok(await usage.GetAsync(ct));

    private static async Task<IResult> GetCodexUsageAsync(CodexUsageReader usage, CancellationToken ct) =>
        Results.Ok(await usage.GetAsync(ct));

    private static bool TryParse(string? raw, DateTimeOffset fallback, out DateTimeOffset value)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            value = fallback;
            return true;
        }
        // A "+" in a query string turns into a space; undo it for "...+02:00" offsets.
        return DateTimeOffset.TryParse(raw.Trim().Replace(' ', '+'), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
    }
}
