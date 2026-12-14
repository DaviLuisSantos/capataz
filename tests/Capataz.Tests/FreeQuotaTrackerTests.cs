using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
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
        return new FreeQuotaTracker(Options.Create(options), store, time);
    }

    [Fact]
    public void OpenRouter_resets_daily_counter_at_midnight_utc()
    {
        var time = new MutableTime(new DateTimeOffset(2026, 12, 14, 23, 55, 0, TimeSpan.Zero));
        var tracker = Tracker(time);

        for (var i = 0; i < 1000; i++)
            tracker.RecordAttempt("openrouter", "openrouter/free", 0, rateLimited: false, dailyExhausted: false);

        Assert.Equal(1000, tracker.GetSnapshot("openrouter").UsedRequestsToday);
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
            await db.Database.MigrateAsync();
        var store = new SqliteEventStore(factory, new TaskEventHub(), time);

        var first = Tracker(time, store);
        for (var i = 0; i < 7; i++)
            first.RecordAttempt("openrouter", "openrouter/free", 5, rateLimited: false, dailyExhausted: false);
        Assert.Equal(7, first.GetSnapshot("openrouter").UsedRequestsToday);

        var reloaded = Tracker(time, store);
        Assert.Equal(7, reloaded.GetSnapshot("openrouter").UsedRequestsToday);
    }
}
