using System.Net;
using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class NnlsTests
{
    [Fact]
    public void Recovers_non_negative_coefficients_exactly_from_noiseless_data()
    {
        // Columns of very different sizes, like token counts of each kind.
        var rng = new Random(7);
        var truth = new[] { 2e-7, 5e-8, 1e-9, 3e-8 };
        var scales = new[] { 2e4, 5e4, 2e6, 1e3 };
        var a = Enumerable.Range(0, 40).Select(_ => scales.Select(s => s * rng.NextDouble()).ToArray()).ToList();
        var b = a.Select(r => r.Zip(truth, (x, w) => x * w).Sum()).ToList();

        var x = Nnls.Solve(a, b);

        for (var j = 0; j < truth.Length; j++)
            Assert.Equal(truth[j], x[j], truth[j] * 1e-6);
    }

    [Fact]
    public void A_coefficient_the_data_wants_negative_is_held_at_zero()
    {
        // Unconstrained least squares gives x = (1, -1); with x >= 0 the best is x = (0.5, 0).
        double[][] a = [[1, 0], [0, 1], [1, 1]];
        double[] b = [1, -1, 0];

        var x = Nnls.Solve(a, b);

        Assert.Equal(0.5, x[0], 9);
        Assert.Equal(0, x[1]);
    }

    [Fact]
    public void The_solution_meets_the_optimality_conditions_on_noisy_data()
    {
        var rng = new Random(3);
        var a = Enumerable.Range(0, 30).Select(_ => Enumerable.Range(0, 5).Select(_ => rng.NextDouble()).ToArray()).ToList();
        var b = a.Select(_ => rng.NextDouble() - 0.5).ToList();

        var x = Nnls.Solve(a, b);

        Assert.All(x, v => Assert.True(v >= 0));
        // Gradient of the residual: zero on the free coefficients, non-positive on the ones held at zero.
        var residual = a.Select((r, i) => b[i] - r.Zip(x, (p, q) => p * q).Sum()).ToList();
        for (var j = 0; j < x.Length; j++)
        {
            var w = a.Select((r, i) => r[j] * residual[i]).Sum();
            if (x[j] > 0)
                Assert.Equal(0, w, 1e-8);
            else
                Assert.True(w <= 1e-8, $"coefficient {j} at zero but its gradient is {w}");
        }
    }

    [Fact]
    public void A_column_without_data_gets_zero_and_empty_input_gives_zeros()
    {
        double[][] a = [[1, 0], [2, 0], [3, 0]];
        var x = Nnls.Solve(a, [2, 4, 6]);
        Assert.Equal(2, x[0], 9);
        Assert.Equal(0, x[1]);

        Assert.Empty(Nnls.Solve([], []));
    }
}

public class QuotaWeightsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    // Fractions of the window per token: output weighs most, cache read least.
    private static readonly QuotaTokenWeights Truth = new(2e-7, 5e-8, 1e-9, 3e-8);
    private static readonly QuotaTokenWeights WeekTruth = new(2e-8, 5e-9, 1e-10, 3e-9);

    /// <summary>A call that ran alone: its tokens (Claude style: input holds the cache too) and the windows it moved.</summary>
    private static WorkerFinished Call(Random rng, double fiveBefore = 0.10, int concurrent = 0, double? fiveDelta = null,
        TimeSpan? since = null)
    {
        long output = rng.Next(500, 20_000), write = rng.Next(0, 50_000), read = rng.Next(0, 2_000_000), fresh = rng.Next(0, 1_000);
        var tokens = new TokenUsage(fresh + write + read, read, write, output, 0);
        var sample = QuotaSample.From(tokens, 0);
        var delta = fiveDelta ?? Truth.Estimate(sample);
        var quota = new QuotaDelta("claude", fiveBefore, fiveBefore + delta, 0.20, 0.20 + WeekTruth.Estimate(sample),
            Now - (since ?? TimeSpan.FromMinutes(3)), Now, concurrent);
        return new WorkerFinished(0, tokens, 1000, false, false, null, 0m, Quota: quota);
    }

    [Fact]
    public void Fits_the_weights_over_the_calls_that_ran_alone()
    {
        var rng = new Random(11);
        var calls = Enumerable.Range(0, 25).Select(_ => Call(rng)).ToList();
        // Left out: calls running together, a reset between the readings, a reading before older than the window,
        // a call without tokens and one without any quota at all.
        calls.Add(Call(rng, concurrent: 1, fiveDelta: 0.5));
        calls.Add(Call(rng, concurrent: 2, fiveDelta: 0.5));
        calls.Add(Call(rng, fiveBefore: 0.9, fiveDelta: -0.8));
        calls.Add(Call(rng, since: TimeSpan.FromHours(6)));
        calls.Add(Call(rng) with { Tokens = null });
        calls.Add(new WorkerFinished(0, new TokenUsage(1, 0, 0, 1, 0), 1, false, false, null));

        var fit = QuotaWeightsService.Fit(calls, QuotaWindows.FiveHour, 20);

        Assert.Null(fit.Refused);
        Assert.Equal((25, 30, 2, 3), (fit.Samples, fit.WithQuota, fit.Concurrent, fit.Unusable));
        var w = fit.Weights!;
        Assert.Equal(Truth.Output, w.Output, Truth.Output * 1e-6);
        Assert.Equal(Truth.CacheWrite, w.CacheWrite, Truth.CacheWrite * 1e-6);
        Assert.Equal(Truth.CacheRead, w.CacheRead, Truth.CacheRead * 1e-6);
        Assert.Equal(Truth.Input, w.Input, Truth.Input * 1e-6);
        Assert.Equal(1, fit.RSquared!.Value, 6);

        // The 7d window has its own weights; the stale reading is within a week, so it counts there.
        var week = QuotaWeightsService.Fit(calls, QuotaWindows.SevenDay, 20);
        Assert.Equal(27, week.Samples);
        Assert.Equal(WeekTruth.Output, week.Weights!.Output, WeekTruth.Output * 1e-6);
    }

    [Fact]
    public void Below_the_minimum_sample_count_there_is_no_fit()
    {
        var rng = new Random(5);
        var fit = QuotaWeightsService.Fit(Enumerable.Range(0, 12).Select(_ => Call(rng)).ToList(), QuotaWindows.FiveHour, 20);

        Assert.Null(fit.Weights);
        Assert.Null(fit.RSquared);
        Assert.Equal(12, fit.Samples);
        Assert.Contains("20", fit.Refused);
    }

    [Theory]
    [InlineData(null, "5h")]
    [InlineData("7d", "7d")]
    [InlineData("week", "7d")]
    [InlineData("5H", "5h")]
    public void Windows_are_parsed(string? raw, string expected)
    {
        Assert.True(QuotaWindows.TryParse(raw, out var window));
        Assert.Equal(expected, window);
        Assert.False(QuotaWindows.TryParse("1d", out _));
    }

    private static async Task SeedAsync(IEventStore store, int calls, string worker = "claude")
    {
        var rng = new Random(21);
        for (var i = 0; i < calls; i++)
        {
            var task = $"t{i}";
            var scope = new EventScope("job-q", task);
            await store.AppendAsync(task, EventTypes.WorkerStarted, new WorkerStarted(worker), scope);
            await store.AppendAsync(task, EventTypes.WorkerFinished, Call(rng), scope);
        }
    }

    [Fact]
    public async Task The_fit_also_reads_repairs_and_lead_attempts()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        var rng = new Random(5);
        // 8 worker runs, 8 Claude repairs and 8 lead attempts: none of the three alone reaches the 20 samples.
        await SeedAsync(env.Store, 8);
        for (var i = 0; i < 8; i++)
        {
            var job = $"job-r{i}";
            var call = Call(rng);
            await env.Store.AppendAsync(job, JobEventTypes.RepairFinished,
                new RepairFinished("subtask:main", 2, 1, true, "claude", call.Tokens, 0.1m, 1000, null, call.Quota),
                new EventScope(job, null));
            var lead = Call(rng);
            await env.Store.AppendAsync(job, JobEventTypes.PlanCreated,
                new PlanCreated(1, new Plan([]), [],
                    [new LeadUsage(lead.Tokens, 0.1m, 1000, "claude-sonnet-5-5", true, 5, "claude", lead.Quota)]),
                new EventScope(job, null));
        }

        var fit = await new QuotaWeightsService(env.Store, Options.Create(new CapatazOptions()), env.Time)
            .FitAsync(QuotaWindows.FiveHour, default);

        Assert.Equal(24, fit.Samples);
        Assert.NotNull(fit.Weights);
    }

    [Fact]
    public async Task With_fitted_weights_a_claude_run_is_estimated_from_its_mean_tokens()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await SeedAsync(env.Store, 24);
        var options = new CapatazOptions();
        var service = new QuotaWeightsService(env.Store, Options.Create(options), env.Time);

        // Off by default.
        Assert.Null(await service.EstimateAsync("claude", default));

        options.Budget.QuotaWeights = "fitted";
        var estimate = await service.EstimateAsync("claude", default);
        Assert.NotNull(estimate);
        var rng = new Random(21);
        var calls = Enumerable.Range(0, 24).Select(_ => QuotaSample.From(Call(rng).Tokens!, 0)).ToList();
        var mean = new QuotaSample(calls.Average(c => c.Output), calls.Average(c => c.CacheWrite), calls.Average(c => c.CacheRead),
            calls.Average(c => c.Input), 0);
        Assert.Equal(100 * Truth.Estimate(mean), estimate.FiveHourPoints, 1e-6);
        Assert.Equal(100 * WeekTruth.Estimate(mean), estimate.SevenDayPoints, 1e-6);
        // Only workers drawing on the Claude subscription hold quota.
        Assert.Null(await service.EstimateAsync("codex", default));
    }

    [Fact]
    public async Task Without_enough_samples_nothing_is_estimated()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await SeedAsync(env.Store, 5);
        var options = new CapatazOptions { Budget = { QuotaWeights = "fitted" } };

        Assert.Null(await new QuotaWeightsService(env.Store, Options.Create(options), env.Time).EstimateAsync("claude", default));
    }

    private sealed class FixedWeights(QuotaEstimate? estimate) : IQuotaWeights
    {
        public Task<QuotaWeightsFit> FitAsync(string window, CancellationToken ct) => throw new NotSupportedException();
        public Task<QuotaEstimate?> EstimateAsync(string worker, CancellationToken ct) => Task.FromResult(estimate);
    }

    [Fact]
    public async Task The_budget_guard_counts_the_quota_held_by_runs_in_flight_only_when_fitted()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        var telemetry = new RateLimitTelemetry();
        // 90% used, threshold 95%: allowed alone.
        telemetry.Report(new RateLimitSnapshot("claude", 0.90, 0.10, env.Time.GetUtcNow().AddHours(1), env.Time.GetUtcNow().AddDays(3),
            env.Time.GetUtcNow()));
        var reservations = new QuotaReservations();
        reservations.Reserve(QuotaScopes.For(new CapatazOptions(), "claude"), "claude", 0m, new QuotaEstimate(3, 0.1));
        var weights = new FixedWeights(new QuotaEstimate(3, 0.1));

        BudgetGuard Guard(string mode) => new(env.Store,
            Options.Create(new CapatazOptions { Budget = { QuotaWeights = mode } }), env.Time, reservations, telemetry, weights);

        Assert.Equal(BudgetAction.Allow, (await Guard("off").CheckWorkerAsync("claude", ["claude"], null, null, false, default)).Action);
        // 90 + 3 held + 3 for this run = 96%.
        Assert.Equal(BudgetAction.Refuse, (await Guard("fitted").CheckWorkerAsync("claude", ["claude"], null, null, false, default)).Action);
    }

    [Fact]
    public void Held_quota_adds_up_over_the_scopes_of_a_source()
    {
        var options = new CapatazOptions();
        var reservations = new QuotaReservations();
        var held = reservations.Reserve(QuotaScopes.For(options, "claude"), "claude", 1m, new QuotaEstimate(2, 0.5));
        reservations.Reserve(QuotaScopes.For(options, "claude"), "claude", 1m, new QuotaEstimate(1, 0.25));
        reservations.Reserve(QuotaScopes.For(options, "codex"), "codex", 1m, new QuotaEstimate(7, 7));
        reservations.Reserve(QuotaScopes.Money, "dsh", 1m);

        Assert.Equal(new QuotaEstimate(3, 0.75), QuotaScopes.HeldQuota(reservations, options, "claude"));
        reservations.Release(held);
        Assert.Equal(new QuotaEstimate(1, 0.25), QuotaScopes.HeldQuota(reservations, options, "claude"));
    }

    [Fact]
    public void Subscription_scope_is_per_account_and_keeps_the_old_form_without_both()
    {
        var options = new CapatazOptions();
        options.Workers["agy-gemini"] = new WorkerEntryOptions { QuotaSource = "antigravity", QuotaScope = "gemini" };
        options.Workers["agy-gemini-2"] = new WorkerEntryOptions { QuotaSource = "antigravity", QuotaScope = "gemini" };
        options.Workers["gemini-sub"] = new WorkerEntryOptions { QuotaSource = "gemini", QuotaScope = "gemini" };

        Assert.Equal("sub:antigravity/gemini", QuotaScopes.For(options, "agy-gemini"));
        Assert.Equal(QuotaScopes.For(options, "agy-gemini"), QuotaScopes.For(options, "agy-gemini-2"));
        Assert.Equal("sub:gemini/gemini", QuotaScopes.For(options, "gemini-sub"));
        Assert.Equal("sub:claude", QuotaScopes.For(options, "claude"));
    }

    private sealed class StaticUsage(ClaudeUsageStatus? status) : IUsageSource
    {
        public ClaudeUsageStatus? Peek() => status;
    }

    private sealed class EmptyHistory : IWorkerHistory
    {
        public Task<IReadOnlyList<HistorySignal>> GetAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<HistorySignal>>([]);
    }

    [Fact]
    public async Task The_router_quota_counts_the_held_share_fitted_or_not()
    {
        var now = DateTimeOffset.UtcNow;
        var status = new ClaudeUsageStatus([new ClaudeUsageWindow("session", null, 60, now.AddHours(4), null)], now);
        var reservations = new QuotaReservations();
        reservations.Reserve("sub:claude", "claude", 0m, new QuotaEstimate(15, 0));

        async Task<QuotaSignal> SignalAsync(string mode)
        {
            var options = new CapatazOptions { Budget = { QuotaWeights = mode }, Router = { QuotaPacing = false } };
            var provider = new RouteSignalsProvider(new Dictionary<string, IUsageSource> { ["claude"] = new StaticUsage(status) },
                new EmptyHistory(), options, reservations: reservations);
            return Assert.Single((await provider.GetAsync("C:\\repo", default)).Quotas, q => q.Worker == "claude");
        }

        // The share held by runs in flight always counts, with or without fitted token weights.
        var off = await SignalAsync("off");
        Assert.Equal(75, off.PacedPercent);
        Assert.Equal(15, off.HeldPoints);
        var fitted = await SignalAsync("fitted");
        Assert.Equal(75, fitted.UsedPercent);
        Assert.Equal(75, fitted.PacedPercent);
    }

    // ---- capataz stats --quota-weights ----

    private static (CliRunner Runner, FakeCapatazHandler Server, StringWriter Out) Cli(QuotaWeightsFit fit)
    {
        var server = new FakeCapatazHandler();
        server.Routes["GET health"] = _ => FakeCapatazHandler.Json(new { status = "ok", version = "1", pid = 1, workingSetBytes = 1 });
        server.Routes["GET stats/quota-weights"] = _ => FakeCapatazHandler.Json(fit);
        var stdout = new StringWriter();
        return (new CliRunner(stdout, new StringWriter(), server), server, stdout);
    }

    [Fact]
    public async Task The_command_shows_the_weights_per_million_tokens()
    {
        var (runner, _, stdout) = Cli(new QuotaWeightsFit("7d", 31, 20, 40, 6, 3, new QuotaTokenWeights(2e-7, 5e-8, 1e-9, 3e-8), 0.912, null));

        var code = await runner.RunAsync(["stats", "--quota-weights", "--window", "7d"], default);

        Assert.Equal(0, code);
        var text = stdout.ToString();
        Assert.Contains("janela 7d", text);
        Assert.Contains("n = 31, R² = 0.912", text);
        Assert.Contains("saída        20.0000", text);
        Assert.Contains("cache read   0.1000", text);
        Assert.Contains("6 com chamada concorrente", text);
    }

    [Fact]
    public async Task The_command_refuses_without_enough_samples_and_rejects_a_bad_window()
    {
        var (runner, _, stdout) = Cli(new QuotaWeightsFit("5h", 4, 20, 4, 0, 0, null, null, "4 amostras utilizáveis; são precisas pelo menos 20"));

        Assert.Equal(1, await runner.RunAsync(["stats", "--quota-weights"], default));
        Assert.Contains("sem ajuste: 4 amostras", stdout.ToString());

        Assert.Equal(2, await runner.RunAsync(["stats", "--quota-weights", "--window", "1d"], default));
    }

    [Fact]
    public async Task The_server_fits_the_weights_from_its_event_log()
    {
        using var factory = new CapatazFactory();
        factory.CreateClient();
        await SeedAsync(factory.Services.GetRequiredService<IEventStore>(), 22);
        var stdout = new StringWriter();
        var runner = new CliRunner(stdout, new StringWriter(), factory.Server.CreateHandler());

        var code = await runner.RunAsync(["stats", "--quota-weights"], default);

        Assert.True(code == 0, stdout.ToString());
        Assert.Contains("n = 22", stdout.ToString());
        Assert.Contains("saída        20.0000", stdout.ToString());
    }
}
