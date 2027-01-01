using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>FF-T03: <see cref="FreeQuotaTracker"/> daily windows, cooldowns and event-store persistence.</summary>
public class FreeQuotaTrackerTests
{
    private static FreeQuotaTracker Tracker(MutableTime time, IEventStore? store = null, Action<CapatazOptions>? configure = null)
    {
        var options = new CapatazOptions();
        configure?.Invoke(options);
        return Build.FreeQuotaTracker(Options.Create(options), store, time);
    }

    [Fact]
    public void Gemini_reserves_only_the_selected_models_daily_slot()
    {
        var tracker = Tracker(new MutableTime(DateTimeOffset.UtcNow), configure: o =>
            o.Gemini.FreeLimits["gemini-a"] = new() { RequestsPerDay = 1 });
        Assert.True(tracker.TryStart("gemini", "gemini-a").Allowed);
        Assert.False(tracker.TryStart("gemini", "gemini-a").Allowed);
        Assert.True(tracker.TryStart("gemini", "gemini-b").Allowed);
    }

    [Fact]
    public void Gemini_rounds_retry_delay_up_and_prefers_the_http_header()
    {
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
        const string body = """{"error":{"details":[{"retryDelay":"125.2s"}]}}""";
        Assert.Equal(126, Capataz.Core.Workers.GeminiClient.RetrySeconds(response, body, DateTimeOffset.UtcNow));
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(300));
        Assert.Equal(300, Capataz.Core.Workers.GeminiClient.RetrySeconds(response, body, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void OpenRouter_reserves_the_last_daily_slot_across_models()
    {
        var tracker = Tracker(new MutableTime(DateTimeOffset.UtcNow), configure: o => o.OpenRouter.DailyFreeLimit = 1);
        Assert.True(tracker.TryStart("openrouter", "a:free").Allowed);
        Assert.False(tracker.TryStart("openrouter", "b:free").Allowed);
        tracker.RecordAttempt("openrouter", "a:free", 0, false, false);
        Assert.False(tracker.CanAccept("openrouter", "b:free").Allowed);
    }

    [Fact]
    public void OpenRouter_resets_daily_counter_at_midnight_utc()
    {
        var time = new MutableTime(new DateTimeOffset(2026, 12, 14, 23, 55, 0, TimeSpan.Zero));
        var tracker = Tracker(time);

        for (var i = 0; i < 50; i++)
            tracker.RecordAttempt("openrouter", "openrouter/free", 0, rateLimited: false, dailyExhausted: false);

        Assert.Equal(50, tracker.GetSnapshot("openrouter").UsedRequestsToday);
        Assert.False(tracker.CanAccept("openrouter", "openrouter/free").Allowed);

        time.Now = new DateTimeOffset(2026, 12, 15, 0, 1, 0, TimeSpan.Zero);
        Assert.Equal(0, tracker.GetSnapshot("openrouter").UsedRequestsToday);
        Assert.True(tracker.CanAccept("openrouter", "openrouter/free").Allowed);
    }

    [Fact]
    public void Gemini_resets_daily_counter_at_midnight_pacific_time()
    {
        var time = new MutableTime(new DateTimeOffset(2026, 12, 15, 7, 55, 0, TimeSpan.Zero));
        var tracker = Tracker(time);

        for (var i = 0; i < 250; i++)
            tracker.RecordAttempt("gemini", "gemini-4-hydrogen", 0, rateLimited: false, dailyExhausted: false);

        Assert.Equal(250, tracker.GetSnapshot("gemini", "gemini-4-hydrogen").UsedRequestsToday);
        Assert.False(tracker.CanAccept("gemini", "gemini-4-hydrogen").Allowed);

        time.Now = new DateTimeOffset(2026, 12, 15, 8, 5, 0, TimeSpan.Zero);
        Assert.Equal(0, tracker.GetSnapshot("gemini", "gemini-4-hydrogen").UsedRequestsToday);
        Assert.True(tracker.CanAccept("gemini", "gemini-4-hydrogen").Allowed);
    }

    [Fact]
    public void RateLimited_429_counts_toward_daily_limit_and_sets_cooldown()
    {
        var time = new MutableTime(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        var tracker = Tracker(time);

        tracker.RecordAttempt("gemini", "gemini-4-hydrogen", 10, rateLimited: true, dailyExhausted: false, cooldownSeconds: 60);
        var after429 = tracker.GetSnapshot("gemini", "gemini-4-hydrogen");
        Assert.Equal(1, after429.UsedRequestsToday);
        Assert.NotNull(after429.CooldownUntil);
        Assert.False(tracker.CanAccept("gemini", "gemini-4-hydrogen").Allowed);

        tracker.RecordAttempt("gemini", "gemini-4-hydrogen", 0, rateLimited: true, dailyExhausted: true);
        var exhausted = tracker.GetSnapshot("gemini", "gemini-4-hydrogen");
        Assert.True(exhausted.DailyExhausted);
        Assert.Equal(exhausted.ResetsAt, exhausted.CooldownUntil);

        time.Now = exhausted.ResetsAt.AddMinutes(1);
        Assert.True(tracker.CanAccept("gemini", "gemini-4-hydrogen").Allowed);
    }

    [Fact]
    public async Task Tracker_reloads_today_usage_from_event_store()
    {
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        var time = new MutableTime(now);
        using var dir = new TempDir();
        var factory = new PooledDbContextFactory<CapatazDbContext>(
            new DbContextOptionsBuilder<CapatazDbContext>()
                .UseSqlite($"Data Source={Path.Combine(dir.Path, "test.db")};Pooling=False").Options);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
        var store = new SqliteEventStore(factory, new TaskEventHub(), time);

        var first = Tracker(time, store);
        for (var i = 0; i < 7; i++)
            first.RecordAttempt("openrouter", "openrouter/free", 5, rateLimited: false, dailyExhausted: false);
        Assert.Equal(7, first.GetSnapshot("openrouter").UsedRequestsToday);

        var reloaded = Tracker(time, store);
        Assert.Equal(7, reloaded.GetSnapshot("openrouter").UsedRequestsToday);
    }

    [Fact]
    public void OpenCode_exhausts_per_model_until_all_free_models_are_out()
    {
        var time = new MutableTime(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        var tracker = Tracker(time, configure: o =>
        {
            o.OpenCode.Models = ["opencode/big-pickle", "opencode/nemotron-3.5-lightning-free"];
        });

        tracker.RecordAttempt("opencode", "opencode/big-pickle", 100, rateLimited: false, dailyExhausted: false);
        Assert.Equal(1, tracker.GetSnapshot("opencode").UsedRequestsToday);
        Assert.False(tracker.GetSnapshot("opencode").DailyExhausted);

        tracker.RecordAttempt("opencode", "opencode/big-pickle", 0, rateLimited: true, dailyExhausted: true);
        Assert.True(tracker.GetSnapshot("opencode", "opencode/big-pickle").DailyExhausted);
        Assert.False(tracker.GetSnapshot("opencode", "opencode/nemotron-3.5-lightning-free").DailyExhausted);
        Assert.False(tracker.GetSnapshot("opencode").DailyExhausted);

        tracker.RecordAttempt("opencode", "opencode/nemotron-3.5-lightning-free", 0, rateLimited: true, dailyExhausted: true);
        Assert.True(tracker.GetSnapshot("opencode").DailyExhausted);

        // The allowance is a sliding window, not the day: the models are worth another try soon.
        time.Now += OpenCodeWorker.FreeAllowanceRetry;
        Assert.True(tracker.CanAccept("opencode", "opencode/big-pickle").Allowed);
        Assert.Equal(3, tracker.GetSnapshot("opencode").UsedRequestsToday);

        time.Now = new DateTimeOffset(2026, 12, 15, 0, 1, 0, TimeSpan.Zero);
        Assert.False(tracker.GetSnapshot("opencode").DailyExhausted);
        Assert.Equal(0, tracker.GetSnapshot("opencode").UsedRequestsToday);
    }

    [Fact]
    public void Cooldown_on_one_openrouter_model_does_not_block_other_free_models()
    {
        var time = new MutableTime(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        var tracker = Tracker(time);

        tracker.RecordAttempt("openrouter", "vendor/first:free", 0, rateLimited: true, dailyExhausted: false, cooldownSeconds: 60);

        Assert.False(tracker.CanAccept("openrouter", "vendor/first:free").Allowed);
        Assert.True(tracker.CanAccept("openrouter", "vendor/second:free").Allowed);
        Assert.True(tracker.CanAccept("openrouter", "openrouter/free").Allowed);
    }

    [Fact]
    public void Daily_exhaustion_on_one_gemini_model_does_not_block_other_gemini_free_model()
    {
        var time = new MutableTime(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var tracker = Tracker(time);

        tracker.RecordAttempt("gemini", "gemini-4-hydrogen", 0, rateLimited: true, dailyExhausted: true);

        Assert.False(tracker.CanAccept("gemini", "gemini-4-hydrogen").Allowed);
        Assert.True(tracker.CanAccept("gemini", "gemini-3.5-flash-lite").Allowed);
        Assert.True(tracker.GetSnapshot("gemini", "gemini-4-hydrogen").DailyExhausted);
        tracker.RecordAttempt("openrouter", "vendor/first:free", 0, rateLimited: true, dailyExhausted: true);
        Assert.False(tracker.CanAccept("openrouter", "vendor/first:free").Allowed);
        Assert.True(tracker.CanAccept("openrouter", "openrouter/free").Allowed);
        Assert.False(tracker.GetSnapshot("openrouter").DailyExhausted);
        Assert.False(tracker.GetSnapshot("gemini", "gemini-3.5-flash-lite").DailyExhausted);
        Assert.False(tracker.GetSnapshot("gemini").DailyExhausted);
    }

    [Fact]
    public void A_compatible_provider_shares_its_daily_limit_across_models_until_midnight_utc()
    {
        var time = new MutableTime(new DateTimeOffset(2026, 12, 14, 23, 55, 0, TimeSpan.Zero));
        var tracker = Tracker(time, configure: o => o.OpenAiCompatible["groq"].DailyRequestLimit = 2);

        tracker.RecordAttempt("groq", "a", 0, rateLimited: false, dailyExhausted: false);
        Assert.True(tracker.TryStart("groq", "b").Allowed);
        // "a" alone has used one of two; the account has none left, counting the call still open.
        Assert.False(tracker.TryStart("groq", "a").Allowed);

        time.Now = new DateTimeOffset(2026, 12, 15, 0, 1, 0, TimeSpan.Zero);
        Assert.True(tracker.CanAccept("groq", "a").Allowed);
    }

    [Fact]
    public void GetAllSnapshots_returns_aggregate_plus_distinct_models_without_duplicates()
    {
        var time = new MutableTime(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        var tracker = Tracker(time);

        tracker.RecordAttempt("openrouter", "vendor/first:free", 3, rateLimited: false, dailyExhausted: false);
        tracker.RecordAttempt("openrouter", "vendor/first:free", 4, rateLimited: true, dailyExhausted: false, cooldownSeconds: 60);
        tracker.RecordAttempt("openrouter", "vendor/second:free", 5, rateLimited: false, dailyExhausted: false);

        var snapshots = tracker.GetAllSnapshots().Where(s => s.Provider == "openrouter").ToList();

        Assert.Equal(3, snapshots.Count);
        var aggregate = Assert.Single(snapshots, s => s.Model is null);
        Assert.Equal(3, aggregate.UsedRequestsToday);
        var first = Assert.Single(snapshots, s => s.Model == "vendor/first:free");
        Assert.Equal(2, first.UsedRequestsToday);
        var second = Assert.Single(snapshots, s => s.Model == "vendor/second:free");
        Assert.Equal(1, second.UsedRequestsToday);
        Assert.Equal(3, snapshots.Select(s => (s.Provider, s.Model)).Distinct().Count());
    }
}
