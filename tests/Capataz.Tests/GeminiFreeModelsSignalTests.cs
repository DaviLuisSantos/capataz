using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Jobs;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>On the free tier, gemini is out of quota when every model it can use is, not only when the provider says so.</summary>
public sealed class GeminiFreeModelsSignalTests
{
    private const string First = "gemini-3.8-flash", Second = "gemini-3.6-flash";

    private sealed class EmptyHistory : IWorkerHistory
    {
        public Task<IReadOnlyList<HistorySignal>> GetAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<HistorySignal>>([]);
    }

    private readonly MutableTime _time = new(new DateTimeOffset(2026, 12, 16, 15, 0, 0, TimeSpan.Zero));
    private readonly CapatazOptions _options = new();
    private readonly FreeQuotaTracker _tracker;

    public GeminiFreeModelsSignalTests()
    {
        _options.Gemini.FreeTierOnly = true;
        _options.Gemini.FreeModels = [First, Second];
        _tracker = Build.FreeQuotaTracker(Options.Create(_options), null, _time);
    }

    private async Task<double> UsedAsync()
    {
        var provider = Build.RouteSignalsProvider(
            new Dictionary<string, IUsageSource>(), new EmptyHistory(), _options, time: _time, freeQuota: _tracker);
        var signals = await provider.GetAsync("", CancellationToken.None);
        return signals.Quotas.Where(q => q.Worker == "gemini").Max(q => q.UsedPercent);
    }

    [Fact]
    public async Task Every_free_model_exhausted_reads_as_no_quota_left()
    {
        _tracker.RecordAttempt("gemini", First, 1, rateLimited: true, dailyExhausted: true);
        _tracker.RecordAttempt("gemini", Second, 1, rateLimited: true, dailyExhausted: true);

        Assert.Equal(100, await UsedAsync());
    }

    [Fact]
    public async Task One_free_model_left_keeps_gemini_available()
    {
        _tracker.RecordAttempt("gemini", First, 1, rateLimited: true, dailyExhausted: true);
        _tracker.RecordAttempt("gemini", Second, 1, rateLimited: false, dailyExhausted: false);

        Assert.True(await UsedAsync() < 90);
    }

    [Fact]
    public async Task Every_free_model_in_a_long_cooldown_reads_as_no_quota_left()
    {
        _tracker.RecordAttempt("gemini", First, 1, rateLimited: true, dailyExhausted: false, cooldownSeconds: 3600);
        _tracker.RecordAttempt("gemini", Second, 1, rateLimited: true, dailyExhausted: false, cooldownSeconds: 3600);

        Assert.Equal(100, await UsedAsync());
    }

    [Fact]
    public async Task A_per_minute_cooldown_does_not_take_gemini_out()
    {
        _tracker.RecordAttempt("gemini", First, 1, rateLimited: true, dailyExhausted: false, cooldownSeconds: 40);
        _tracker.RecordAttempt("gemini", Second, 1, rateLimited: true, dailyExhausted: false, cooldownSeconds: 40);

        Assert.True(await UsedAsync() < 90);
    }
}
