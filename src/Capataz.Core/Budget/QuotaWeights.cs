using System.Collections.Concurrent;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Budget;

/// <summary>The windows of a subscription the weights are fitted for.</summary>
public static class QuotaWindows
{
    public const string FiveHour = "5h";
    public const string SevenDay = "7d";

    public static bool TryParse(string? raw, out string window)
    {
        window = (raw ?? FiveHour).Trim().ToLowerInvariant() switch
        {
            "5h" or "five_hour" or "session" or "" => FiveHour,
            "7d" or "seven_day" or "week" => SevenDay,
            _ => "",
        };
        return window.Length > 0;
    }

    public static TimeSpan Duration(string window) => window == SevenDay ? TimeSpan.FromDays(7) : TimeSpan.FromHours(5);
}

/// <summary>
/// One call: its tokens by kind and how much the window moved (utilization, a fraction of 0 to 1). Input counts only
/// the fresh input: Claude's <c>InputTokens</c> also holds the cache reads and writes.
/// </summary>
public sealed record QuotaSample(double Output, double CacheWrite, double CacheRead, double Input, double Delta)
{
    public static QuotaSample From(TokenUsage t, double delta) => new(
        t.OutputTokens + t.ReasoningOutputTokens,
        t.CacheWriteInputTokens,
        t.CachedInputTokens,
        Math.Max(0, t.InputTokens - t.CachedInputTokens - t.CacheWriteInputTokens),
        delta);

    public double[] Features => [Output, CacheWrite, CacheRead, Input];
}

/// <summary>Window utilization (a fraction of 0 to 1) used by one token of each kind.</summary>
/// <summary>One Claude call as the fit sees it: its tokens and how it moved the windows.</summary>
public sealed record QuotaCall(TokenUsage? Tokens, QuotaDelta? Quota);

public sealed record QuotaTokenWeights(double Output, double CacheWrite, double CacheRead, double Input)
{
    public double Estimate(QuotaSample tokens) =>
        Output * tokens.Output + CacheWrite * tokens.CacheWrite + CacheRead * tokens.CacheRead + Input * tokens.Input;
}

/// <summary>
/// The fit of Δutilization ≈ w_out·out + w_cw·cacheWrite + w_cr·cacheRead + w_in·input over the calls that ran alone.
/// <see cref="Weights"/> is null when <see cref="Refused"/> says why there is no fit. <see cref="WithQuota"/> counts the
/// calls that carried a delta; <see cref="Concurrent"/> and <see cref="Unusable"/> the ones left out (others running,
/// or no reading before, a reset between the readings, no tokens).
/// </summary>
public sealed record QuotaWeightsFit(
    string Window, int Samples, int MinSamples, int WithQuota, int Concurrent, int Unusable,
    QuotaTokenWeights? Weights, double? RSquared, string? Refused);

/// <summary>Share of each window a run is expected to use, in percentage points.</summary>
public sealed record QuotaEstimate(double FiveHourPoints, double SevenDayPoints);

public interface IQuotaWeights
{
    Task<QuotaWeightsFit> FitAsync(string window, CancellationToken ct);

    /// <summary>
    /// Points of each window a run of <paramref name="worker"/> is expected to use: the fitted weights times the mean
    /// tokens of its recent runs. Null when <c>Budget:QuotaWeights</c> is not "fitted", the worker does not draw on
    /// the Claude subscription, either fit was refused or the worker has no recent run.
    /// </summary>
    Task<QuotaEstimate?> EstimateAsync(string worker, CancellationToken ct);
}

/// <summary>Fits the token weights from the <c>worker.finished</c> events (see <see cref="QuotaDelta"/>).</summary>
public sealed class QuotaWeightsService(
    IEventStore store,
    IOptions<CapatazOptions> options,
    TimeProvider time)
    : IQuotaWeights
{
    public const string ClaudeSource = "claude";
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan TokenHistory = TimeSpan.FromDays(30);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (QuotaWeightsFit Fit, DateTimeOffset ExpiresAt)> _fits = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (QuotaSample? Mean, DateTimeOffset ExpiresAt)> _means = new(StringComparer.OrdinalIgnoreCase);

    public async Task<QuotaWeightsFit> FitAsync(string window, CancellationToken ct)
    {
        var events = await store.ReadByTypesAsync(
                [EventTypes.WorkerFinished, JobEventTypes.RepairFinished, JobEventTypes.PlanCreated, JobEventTypes.PlanAmended,
                    JobEventTypes.SubtaskBlocked, JobEventTypes.AdvisorAnswered],
                DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct)
            .ConfigureAwait(false);
        return Fit(Calls(events), window, options.Value.Budget.QuotaWeightsMinSamples);
    }

    /// <summary>
    /// Every Claude call that recorded its tokens and quota delta: workers (<c>worker.finished</c>), repairs
    /// (<c>repair.finished</c>), the lead's attempts (<c>plan.created</c>) and changes to the plan and the advisor (<c>advisor.answered</c>).
    /// Workers alone are rare when the router keeps Claude for planning and escalation.
    /// </summary>
    public static IEnumerable<QuotaCall> Calls(IEnumerable<TaskEvent> events)
    {
        foreach (var e in events)
        {
            switch (e.Type)
            {
                case EventTypes.WorkerFinished:
                    var w = e.GetPayload<WorkerFinished>();
                    yield return new QuotaCall(w.Tokens, w.Quota);
                    break;
                case JobEventTypes.RepairFinished:
                    var r = e.GetPayload<RepairFinished>();
                    yield return new QuotaCall(r.Tokens, r.Quota);
                    break;
                case JobEventTypes.PlanCreated or JobEventTypes.PlanAmended or JobEventTypes.SubtaskBlocked:
                    foreach (var a in EffectivePlan.LeadCalls(e))
                        yield return new QuotaCall(a.Tokens, a.Quota);
                    break;
                case JobEventTypes.AdvisorAnswered:
                    var q = e.GetPayload<AdvisorAnswered>();
                    yield return new QuotaCall(q.Tokens, q.Quota);
                    break;
            }
        }
    }

    /// <summary>The fit over the given worker runs; refused below <paramref name="minSamples"/> usable samples.</summary>
    public static QuotaWeightsFit Fit(IEnumerable<WorkerFinished> finished, string window, int minSamples) =>
        Fit(finished.Select(f => new QuotaCall(f.Tokens, f.Quota)), window, minSamples);

    /// <summary>The fit over the given calls; refused below <paramref name="minSamples"/> usable samples.</summary>
    public static QuotaWeightsFit Fit(IEnumerable<QuotaCall> finished, string window, int minSamples)
    {
        var (samples, withQuota, concurrent, unusable) = Samples(finished, window);
        minSamples = Math.Max(1, minSamples);
        if (samples.Count < minSamples)
            return new QuotaWeightsFit(window, samples.Count, minSamples, withQuota, concurrent, unusable, null, null,
                $"{samples.Count} amostras utilizáveis; são precisas pelo menos {minSamples} (chamadas com 'quota' e sem chamada concorrente)");

        var x = Nnls.Solve(samples.Select(s => s.Features).ToList(), samples.Select(s => s.Delta).ToList());
        var weights = new QuotaTokenWeights(x[0], x[1], x[2], x[3]);
        return new QuotaWeightsFit(window, samples.Count, minSamples, withQuota, concurrent, unusable, weights,
            RSquared(samples, weights), null);
    }

    /// <summary>
    /// The usable samples of a window: a call that ran alone (<c>Concurrent == 0</c>), with tokens and a reading before
    /// and after it no further apart than the window (a reset in between would hide the use), whose window did not go
    /// down (it reset).
    /// </summary>
    public static (List<QuotaSample> Samples, int WithQuota, int Concurrent, int Unusable) Samples(
        IEnumerable<WorkerFinished> finished, string window) =>
        Samples(finished.Select(f => new QuotaCall(f.Tokens, f.Quota)), window);

    public static (List<QuotaSample> Samples, int WithQuota, int Concurrent, int Unusable) Samples(
        IEnumerable<QuotaCall> finished, string window)
    {
        var samples = new List<QuotaSample>();
        int withQuota = 0, concurrent = 0, unusable = 0;
        var length = QuotaWindows.Duration(window);
        foreach (var f in finished)
        {
            if (f.Quota is not { } q || !string.Equals(q.Source, ClaudeSource, StringComparison.OrdinalIgnoreCase))
                continue;
            withQuota++;
            if (q.Concurrent > 0)
            {
                concurrent++;
                continue;
            }
            var (before, after) = window == QuotaWindows.SevenDay
                ? (q.SevenDayBefore, q.SevenDayAfter)
                : (q.FiveHourBefore, q.FiveHourAfter);
            if (f.Tokens is not { } tokens || before is not { } b || after is not { } a || q.BeforeAt is not { } at
                || q.AfterAt - at > length || a < b)
            {
                unusable++;
                continue;
            }
            samples.Add(QuotaSample.From(tokens, a - b));
        }
        return (samples, withQuota, concurrent, unusable);
    }

    /// <summary>1 − SS_res / SS_tot around the mean; null when every delta is the same.</summary>
    public static double? RSquared(IReadOnlyList<QuotaSample> samples, QuotaTokenWeights weights)
    {
        if (samples.Count == 0)
            return null;
        var mean = samples.Average(s => s.Delta);
        var total = samples.Sum(s => (s.Delta - mean) * (s.Delta - mean));
        if (total <= 0)
            return null;
        var residual = samples.Sum(s => Math.Pow(s.Delta - weights.Estimate(s), 2));
        return 1 - residual / total;
    }

    public async Task<QuotaEstimate?> EstimateAsync(string worker, CancellationToken ct)
    {
        var o = options.Value;
        if (!o.Budget.QuotaWeightsFitted
            || !string.Equals(WorkerDefaults.Resolve(worker, o).QuotaSource, ClaudeSource, StringComparison.OrdinalIgnoreCase))
            return null;
        var five = await CachedFitAsync(QuotaWindows.FiveHour, ct).ConfigureAwait(false);
        var seven = await CachedFitAsync(QuotaWindows.SevenDay, ct).ConfigureAwait(false);
        if (five.Weights is null || seven.Weights is null)
            return null;
        if (await MeanTokensAsync(worker, ct).ConfigureAwait(false) is not { } mean)
            return null;
        return new QuotaEstimate(100 * five.Weights.Estimate(mean), 100 * seven.Weights.Estimate(mean));
    }

    private async Task<QuotaWeightsFit> CachedFitAsync(string window, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_fits.TryGetValue(window, out var cached) && cached.ExpiresAt > now)
            return cached.Fit;
        var fit = await FitAsync(window, ct).ConfigureAwait(false);
        _fits[window] = (fit, now + CacheFor);
        return fit;
    }

    /// <summary>The mean tokens of the worker's runs of the last 30 days; null without one.</summary>
    private async Task<QuotaSample?> MeanTokensAsync(string worker, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_means.TryGetValue(worker, out var cached) && cached.ExpiresAt > now)
            return cached.Mean;
        var from = now - TokenHistory;
        var started = await store.ReadByTypesAsync([EventTypes.WorkerStarted], from.AddDays(-2), DateTimeOffset.MaxValue, ct)
            .ConfigureAwait(false);
        var workerOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in started)
            workerOf[e.TaskId] = e.GetPayload<WorkerStarted>().Worker;
        var finished = await store.ReadByTypesAsync([EventTypes.WorkerFinished], from, DateTimeOffset.MaxValue, ct)
            .ConfigureAwait(false);
        var runs = finished
            .Where(e => workerOf.TryGetValue(e.TaskId, out var w) && string.Equals(w, worker, StringComparison.OrdinalIgnoreCase))
            .Select(e => e.GetPayload<WorkerFinished>().Tokens)
            .OfType<TokenUsage>()
            .Select(t => QuotaSample.From(t, 0))
            .ToList();
        QuotaSample? mean = runs.Count == 0 ? null
            : new QuotaSample(runs.Average(r => r.Output), runs.Average(r => r.CacheWrite), runs.Average(r => r.CacheRead),
                runs.Average(r => r.Input), 0);
        _means[worker] = (mean, now + CacheFor);
        return mean;
    }
}
