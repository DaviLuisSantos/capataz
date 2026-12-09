using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>The bandit's cost weight paced once a day to the money budget, and kept across restarts.</summary>
public sealed class LambdaPacerTests : IDisposable
{
    private readonly TempDir _data = new("capataz-lambda");
    private readonly CapatazOptions _options = new();
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero));
    private readonly Spending _budget = new();

    public LambdaPacerTests()
    {
        _options.Router.Bandit.Pacing = true;
        _options.Router.Bandit.LambdaPerUsd = 1.5;
        _options.Router.Bandit.PacingEta = 0.5;
        // December has 31 days: US$ 10 a day.
        _options.Budget.MonthlyMoneyUsd = 310;
    }

    public void Dispose() => _data.Dispose();

    private string FilePath => Path.Combine(_data.Path, "lambda.json");

    private LambdaPacer Pacer() => new(Options.Create(_options), _budget, FilePath, _clock);

    [Fact]
    public async Task Off_or_without_a_money_limit_nothing_is_paced()
    {
        _options.Router.Bandit.Pacing = false;
        Assert.Null(await Pacer().PacedAsync(CancellationToken.None));

        _options.Router.Bandit.Pacing = true;
        _options.Budget.MonthlyMoneyUsd = null;
        Assert.Null(await Pacer().PacedAsync(CancellationToken.None));
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task Each_day_that_ended_moves_lambda_by_its_spending_against_the_daily_budget()
    {
        Assert.Equal(1.5, await Pacer().PacedAsync(CancellationToken.None));
        Assert.True(File.Exists(FilePath));

        // The 9th spent twice its budget, the 10th exactly its budget.
        _budget.ByDay[new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.Zero)] = 20m;
        _budget.ByDay[new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero)] = 10m;
        _clock.Now = new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero);

        Assert.Equal(2.0, (await Pacer().PacedAsync(CancellationToken.None))!.Value, 6);
        Assert.Equal(2, _budget.Reads);

        // Kept in the file: the same day is not paced again, by a new instance (a restart) either.
        Assert.Equal(2.0, (await Pacer().PacedAsync(CancellationToken.None))!.Value, 6);
        Assert.Equal(2, _budget.Reads);
    }

    [Fact]
    public async Task Lambda_never_goes_below_its_floor()
    {
        _options.Router.Bandit.LambdaMinPerUsd = 0.4;
        await Pacer().PacedAsync(CancellationToken.None);
        // Five days without any paid run.
        _clock.Now = _clock.Now.AddDays(5);

        Assert.Equal(0.4, await Pacer().PacedAsync(CancellationToken.None));
    }

    [Fact]
    public void One_step_follows_the_formula()
    {
        Assert.Equal(1.5 + 0.5 * (15 - 10) / 10.0, LambdaPacer.Step(1.5, 15, 10, 0.5, 0.1), 9);
        Assert.Equal(0.1, LambdaPacer.Step(0.2, 0, 10, 0.5, 0.1));
        Assert.Equal(1.5, LambdaPacer.Step(1.5, 3, 0, 0.5, 0.1));
    }

    [Fact]
    public async Task A_damaged_file_starts_again_from_the_configured_lambda()
    {
        await File.WriteAllTextAsync(FilePath, "{ not json");

        Assert.Equal(1.5, await Pacer().PacedAsync(CancellationToken.None));
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Spending : IBudgetGuard
    {
        public Dictionary<DateTimeOffset, decimal> ByDay { get; } = [];
        public int Reads { get; private set; }

        public Task<decimal> MoneySpentAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(ByDay.GetValueOrDefault(from));
        }

        public Task<BudgetDecision> CheckWorkerAsync(
            string worker, IReadOnlyList<string> allowedWorkers, string? jobId, string? subtaskId, bool force, CancellationToken ct) =>
            Task.FromResult(new BudgetDecision(BudgetAction.Allow, worker, null));

        public Task<BudgetDecision> CheckClaudeCallAsync(string? jobId, bool force, CancellationToken ct) =>
            Task.FromResult(new BudgetDecision(BudgetAction.Allow, "claude", null));

        public Task<BudgetStatus> GetStatusAsync(DateTimeOffset? now, CancellationToken ct) => throw new NotSupportedException();
    }
}
