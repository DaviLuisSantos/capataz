using System.Globalization;
using Capataz.Core.Budget;
using Capataz.Core;
using Capataz.Core.Stats;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

public static class StatsEndpoints
{
    public static IEndpointRouteBuilder MapStatsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/stats", GetStatsAsync);
        app.MapGet("/stats/advisor", GetAdvisorAsync);
        app.MapGet("/paired/candidates", (string? name, IPairedReportService paired, CancellationToken ct) =>
            paired.CandidatesAsync(string.IsNullOrWhiteSpace(name) ? "conjunto" : name.Trim(), ct));
        app.MapGet("/paired/{set}", (string set, IPairedReportService paired, CancellationToken ct) => paired.GetAsync(set, ct));
        app.MapGet("/stats/repairs", async (IRepairStats repairs, CancellationToken ct) => (await repairs.GetAsync(ct)).Arms);
        app.MapGet("/stats/duels", async (IDuelSource duels, IOptions<CapatazOptions> options, CancellationToken ct) =>
            DuelReport.Build(await duels.ResultsAsync(ct), options.Value.Duel.Smoothing));
        app.MapGet("/budget", GetBudgetAsync);
        app.MapGet("/claude/usage", GetClaudeUsageAsync);
        app.MapGet("/codex/usage", GetCodexUsageAsync);
        app.MapGet("/antigravity/usage", GetAntigravityUsageAsync);
        return app;
    }

    private static async Task<IResult> GetStatsAsync(string? from, string? to, IStatsService stats, TimeProvider time, CancellationToken ct)
    {
        if (!TryParsePeriod(from, to, time, out var start, out var end, out var problem))
            return problem!;
        return Results.Ok(await stats.GetAsync(start, end, ct));
    }

    private static async Task<IResult> GetAdvisorAsync(string? from, string? to, IAdvisorReportService advisor, TimeProvider time, CancellationToken ct)
    {
        if (!TryParsePeriod(from, to, time, out var start, out var end, out var problem))
            return problem!;
        return Results.Ok(await advisor.GetAsync(start, end, ct));
    }

    /// <summary>The requested period; by default the current month (UTC).</summary>
    private static bool TryParsePeriod(string? from, string? to, TimeProvider time,
        out DateTimeOffset start, out DateTimeOffset end, out IResult? problem)
    {
        var now = time.GetUtcNow();
        var monthStart = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        end = default;
        problem = null;

        if (!TryParse(from, monthStart, out start))
            problem = Results.ValidationProblem(new Dictionary<string, string[]> { ["from"] = ["Not a valid ISO 8601 date."] });
        else if (!TryParse(to, monthStart.AddMonths(1), out end))
            problem = Results.ValidationProblem(new Dictionary<string, string[]> { ["to"] = ["Not a valid ISO 8601 date."] });
        else if (end <= start)
            problem = Results.ValidationProblem(new Dictionary<string, string[]> { ["to"] = ["'to' must be after 'from'."] });

        return problem is null;
    }

    private static async Task<IResult> GetBudgetAsync(IBudgetGuard guard, ILambdaPacer pacer, CancellationToken ct) =>
        Results.Ok(await guard.GetStatusAsync(null, ct) with { BanditLambdaPerUsd = await pacer.PacedAsync(ct) });

    private static async Task<IResult> GetClaudeUsageAsync(ClaudeUsageReader usage, CancellationToken ct) =>
        Results.Ok(await usage.GetAsync(ct));

    private static async Task<IResult> GetCodexUsageAsync(CodexUsageReader usage, CancellationToken ct) =>
        Results.Ok(await usage.GetAsync(ct));

    private static async Task<IResult> GetAntigravityUsageAsync(AntigravityUsageReader usage, CancellationToken ct) =>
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
