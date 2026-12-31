using System.Globalization;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Api;
using Capataz.Core.Budget;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Fleet;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

public static class StatsEndpoints
{
    public static IEndpointRouteBuilder MapStatsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/stats", GetStatsAsync);
        app.MapGet("/stats/efficiency", GetEfficiencyAsync);
        app.MapGet("/stats/free-calls", GetFreeCallsAsync);
        app.MapGet("/stats/advisor", GetAdvisorAsync);
        app.MapGet("/jobs/{id}/timing", GetTimingAsync);
        app.MapGet("/stats/key-spend", GetKeySpendAsync);
        app.MapGet("/paired/candidates", (string? name, IPairedReportService paired, CancellationToken ct) =>
            paired.CandidatesAsync(string.IsNullOrWhiteSpace(name) ? "conjunto" : name.Trim(), ct));
        app.MapGet("/paired/{set}", (string set, IPairedReportService paired, CancellationToken ct) => paired.GetAsync(set, ct));
        app.MapGet("/golden", (IGoldenService golden) =>
            golden.Load() is { } set ? Results.Ok(set) : Results.NotFound());
        app.MapGet("/golden/candidates", (int? limit, IGoldenService golden, CancellationToken ct) =>
            golden.CandidatesAsync(limit is > 0 ? limit.Value : GoldenService.DefaultCandidates, ct));
        app.MapPost("/golden/init", async (int? limit, bool? force, IGoldenService golden, CancellationToken ct) =>
            await golden.InitAsync(limit is > 0 ? limit.Value : GoldenService.DefaultCandidates, force == true, ct) is { } result
                ? Results.Ok(result)
                : Results.Problem($"{golden.FilePath} already exists (curated tasks would be lost); use force to replace it.",
                    statusCode: StatusCodes.Status409Conflict));
        app.MapGet("/golden/report", (IGoldenService golden, CancellationToken ct) => golden.ReportAsync(ct));
        app.MapGet("/golden/eval", (string? run, IGoldenEval eval, CancellationToken ct) =>
            eval.EvalAsync(string.IsNullOrWhiteSpace(run) ? null : run.Trim(), ct));
        app.MapGet("/stats/errors", GetErrorStatsAsync);
        app.MapGet("/stats/quota-weights", async (string? window, IQuotaWeights weights, CancellationToken ct) =>
            QuotaWindows.TryParse(window, out var w)
                ? Results.Ok(await weights.FitAsync(w, ct))
                : Results.ValidationProblem(new Dictionary<string, string[]> { ["window"] = ["Use 5h or 7d."] }));
        app.MapGet("/stats/trajectory", GetTrajectoryAsync);
        app.MapGet("/stats/repairs", async (IRepairStats repairs, CancellationToken ct) => (await repairs.GetAsync(ct)).Arms.Where(a => a.Repo is null).ToList());
        app.MapGet("/stats/duels", async (IDuelSource duels, IOptions<CapatazOptions> options, CancellationToken ct) =>
            DuelReport.Build(await duels.ResultsAsync(ct), options.Value.Duel.Smoothing));
        app.MapGet("/budget", GetBudgetAsync);
        app.MapGet("/free/usage", (IFreeQuotaTracker freeQuota) => Results.Ok(freeQuota.GetAllSnapshots()));
        app.MapGet("/claude/usage", GetClaudeUsageAsync);
        app.MapGet("/codex/usage", GetCodexUsageAsync);
        app.MapGet("/antigravity/usage", GetAntigravityUsageAsync);
        return app;
    }

    /// <param name="installation">Empty for this one, <c>all</c>, or the id or name of one that sends its data here.</param>
    private static async Task<IResult> GetStatsAsync(
        string? from, string? to, string? installation, FleetService fleet, TimeProvider time, CancellationToken ct)
    {
        if (!TryParsePeriod(from, to, time, out var start, out var end, out var problem))
            return problem!;
        return await fleet.StatsOfAsync(installation, ct) is { } stats
            ? Results.Ok(await stats.GetAsync(start, end, ct))
            : Results.Problem($"No single installation is called '{installation}'; GET /fleet lists them.",
                statusCode: StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> GetFreeCallsAsync(string? from, string? to, string? jobId,
        DataPaths paths, IEventStore store, TimeProvider time, IOptions<CapatazOptions> settings, IModelQuarantine quarantine, CancellationToken ct)
    {
        if (!TryParse(to, time.GetUtcNow(), out var end)
            || !TryParse(from, end < DateTimeOffset.MinValue.AddDays(7) ? DateTimeOffset.MinValue : end.AddDays(-7), out var start)
            || end <= start)
            return Results.BadRequest("Expected ISO 8601 dates with from earlier than to.");
        var config = settings.Value.FreeCalls;
        var report = await FreeCallTelemetry.ReadAsync(paths.Root, store, start, end, ct, jobId);
        return Results.Ok(new { config.Enabled, config.CollectTelemetry, config.ReservePercent, config.UnknownLimit,
            report.TrackingSince, report.Current, report.Previous, report.SavingsPercent, report.Jobs,
            Quarantined = quarantine.Active(time.GetUtcNow()),
            SearchIndexRebuilds = DatabaseHealth.Rebuilds(paths.Root).Where(at => at >= start && at < end).ToList() });
    }

    private static async Task<IResult> GetEfficiencyAsync(string? from, string? to, IStatsService stats, TimeProvider time, CancellationToken ct)
    {
        if (!TryParsePeriod(from, to, time, out var start, out var end, out var problem))
            return problem!;
        return Results.Ok(await stats.GetEfficiencyAsync(start, end, ct));
    }

    private static async Task<IResult> GetTimingAsync(string id, IEventStore store, CancellationToken ct)
    {
        var events = await store.ReadJobAsync(id, 0, ct).ConfigureAwait(false);
        return events.Count == 0
            ? Results.Problem($"Job '{id}' not found.", statusCode: StatusCodes.Status404NotFound)
            : Results.Ok(JobTiming.Compute(events));
    }

    private static async Task<IResult> GetAdvisorAsync(string? from, string? to, IAdvisorReportService advisor, TimeProvider time, CancellationToken ct)
    {
        if (!TryParsePeriod(from, to, time, out var start, out var end, out var problem))
            return problem!;
        return Results.Ok(await advisor.GetAsync(start, end, ct));
    }

    /// <summary>The trajectory rule in shadow mode over the history (by default all of it).</summary>
    private static async Task<IResult> GetTrajectoryAsync(string? from, string? to, ITrajectoryShadow shadow, CancellationToken ct)
    {
        if (!TryParse(from, DateTimeOffset.MinValue, out var start))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["from"] = ["Not a valid ISO 8601 date."] });
        if (!TryParse(to, DateTimeOffset.MaxValue, out var end))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["to"] = ["Not a valid ISO 8601 date."] });
        return Results.Ok(await shadow.GetAsync(start, end, ct));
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

    private static async Task<IResult> GetBudgetAsync(IBudgetGuard guard, ILambdaPacer pacer, CancellationToken ct,
        IFreeQuotaTracker? freeQuota = null)
    {
        var status = await guard.GetStatusAsync(null, ct);
        return Results.Ok(status with
        {
            BanditLambdaPerUsd = await pacer.PacedAsync(ct),
            FreeQuotas = freeQuota?.GetAllSnapshots(),
        });
    }

    private static async Task<IResult> GetClaudeUsageAsync(ClaudeUsageReader usage, CancellationToken ct) =>
        Results.Ok(await usage.GetAsync(ct));

    private static async Task<IResult> GetCodexUsageAsync(CodexUsageReader usage, CancellationToken ct) =>
        Results.Ok(await usage.GetAsync(ct));

    private static async Task<IResult> GetAntigravityUsageAsync(AntigravityUsageReader usage, CancellationToken ct) =>
        Results.Ok(await usage.GetAsync(ct));

    private static async Task<IResult> GetKeySpendAsync(
        IStatsService stats,
        IOptions<CapatazOptions> options,
        IOpenRouterClient? openRouter = null,
        CancellationToken ct = default)
    {
        var varName = options.Value.OpenRouter.ApiKeyVariable;
        var apiKey = string.IsNullOrWhiteSpace(varName) ? null : Environment.GetEnvironmentVariable(varName);
        var configuredHash = ApiKeyFingerprint.Of(apiKey);

        var localByHash = stats is StatsService statsService
            ? await statsService.GetLocalSpendByKeyHashAsync(ct: ct).ConfigureAwait(false)
            : new Dictionary<string, decimal>();

        var remote = openRouter is OpenRouterClient client
            ? await client.GetKeyUsageAsync(ct).ConfigureAwait(false)
            : null;

        var items = new List<KeySpendDto>();
        if (remote is not null)
        {
            var localSpent = !string.IsNullOrEmpty(remote.KeyHash)
                ? localByHash.GetValueOrDefault(remote.KeyHash)
                : 0m;
            items.Add(remote with { LocalSpentUsd = localSpent });
        }
        else if (!string.IsNullOrEmpty(configuredHash))
        {
            items.Add(new KeySpendDto(
                Provider: "openrouter",
                KeyHash: configuredHash,
                UsageUsd: null,
                UsageDailyUsd: null,
                UsageWeeklyUsd: null,
                UsageMonthlyUsd: null,
                LimitUsd: null,
                LimitRemainingUsd: null,
                LocalSpentUsd: localByHash.GetValueOrDefault(configuredHash)));
        }

        return Results.Ok(items);
    }

    private static async Task<IResult> GetErrorStatsAsync(
        int? days, string? worker, string? origin, IEventStore store, TimeProvider time, CancellationToken ct) =>
        Results.Ok(await BuildErrorStatsAsync(store, time.GetUtcNow(), days, ct, worker, origin).ConfigureAwait(false));

    /// <summary>
    /// Groups the job.failed events of the last <paramref name="days"/> days by category, newest examples first.
    /// Legacy events without a category are classified from their reason; a needs_human reason with the Other
    /// category borrows the reason of the job's last task.failed event.
    /// </summary>
    public static async Task<ErrorStatsResponse> BuildErrorStatsAsync(
        IEventStore store, DateTimeOffset now, int? days, CancellationToken ct = default, string? worker = null, string? origin = null)
    {
        var window = Math.Clamp(days ?? 7, 1, 365);
        var events = await store.ReadByTypesAsync([JobEventTypes.JobFailed], now.AddDays(-window), now, ct)
            .ConfigureAwait(false);

        // Group by job id and keep only the newest job.failed event per job
        var latestPerJob = events
            .Where(e => e.JobId is not null)
            .GroupBy(e => e.JobId!)
            .Select(g => g.OrderByDescending(x => x.Id).First())
            .ToList();

        var entries = new List<(long Id, FailureCategory Category, ErrorExample Example, string JobId)>();
        foreach (var e in latestPerJob)
        {
            var jobFailed = e.GetPayload<JobFailed>();
            var reason = jobFailed.Reason;
            var category = jobFailed.Category;
            var jobId = e.JobId!;

            // Recompute category when stored category is Loop or Other
            if (category == FailureCategory.Loop || category == FailureCategory.Other)
            {
                category = FailureCategoryClassifier.Classify(reason);
            }

            // For needs_human reason, use the newest task.failed event of the job whose reason does not contain needs_human
            if (reason.Contains(JobRunner.NeedsHuman, StringComparison.OrdinalIgnoreCase))
            {
                var jobEvents = await store.ReadJobAsync(jobId, ct: ct).ConfigureAwait(false);
                var taskFailed = jobEvents
                    .Where(x => x.Type == EventTypes.TaskFailed)
                    .Select(x => x.GetPayload<TaskFailed>())
                    .LastOrDefault(tf => !tf.Reason.Contains(JobRunner.NeedsHuman, StringComparison.OrdinalIgnoreCase));
                if (taskFailed is not null)
                {
                    reason = taskFailed.Reason;
                    category = FailureCategoryClassifier.Classify(reason);
                }
            }

            entries.Add((e.Id, category, new ErrorExample(jobId, e.OccurredAt, Cut(reason, 300)), jobId));
        }

        // Apply origin filter (case-insensitive match on JobState.Origin.Channel)
        if (!string.IsNullOrWhiteSpace(origin))
        {
            var originLower = origin.Trim().ToLowerInvariant();
            var filteredEntries = new List<(long Id, FailureCategory Category, ErrorExample Example, string JobId)>();
            foreach (var entry in entries)
            {
                var jobEvents = await store.ReadJobAsync(entry.JobId, ct: ct).ConfigureAwait(false);
                var jobState = JobProjection.Fold(jobEvents, now);
                if (jobState.Origin?.Channel?.Equals(originLower, StringComparison.OrdinalIgnoreCase) == true)
                {
                    filteredEntries.Add(entry);
                }
            }
            entries = filteredEntries;
        }

        // Apply worker filter (case-insensitive match on any subtask worker)
        if (!string.IsNullOrWhiteSpace(worker))
        {
            var workerLower = worker.Trim().ToLowerInvariant();
            var filteredEntries = new List<(long Id, FailureCategory Category, ErrorExample Example, string JobId)>();
            foreach (var entry in entries)
            {
                var jobEvents = await store.ReadJobAsync(entry.JobId, ct: ct).ConfigureAwait(false);
                var jobState = JobProjection.Fold(jobEvents, now);
                if (jobState.Subtasks.Any(s => s.Worker.Equals(workerLower, StringComparison.OrdinalIgnoreCase)))
                {
                    filteredEntries.Add(entry);
                }
            }
            entries = filteredEntries;
        }

        var categories = entries
            .GroupBy(x => x.Category)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key)
            .Select(g => new ErrorCategoryStats(
                JsonNamingPolicy.SnakeCaseLower.ConvertName(g.Key.ToString()),
                g.Count(),
                g.OrderByDescending(x => x.Example.At)
                    .ThenByDescending(x => x.Id)
                    .Take(3)
                    .Select(x => x.Example)
                    .ToList()))
            .ToList();

        return new ErrorStatsResponse(window, entries.Count, categories);
    }

    private static string Cut(string? text, int max) =>
        text is null ? "" : text.Length <= max ? text : text[..max];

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

    public sealed record ErrorStatsResponse(int Days, int Total, IReadOnlyList<ErrorCategoryStats> Categories);

    public sealed record ErrorCategoryStats(string Category, int Count, IReadOnlyList<ErrorExample> Examples);

    public sealed record ErrorExample(string JobId, DateTimeOffset At, string Reason);
}
