using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Persistence;

namespace Capataz.Tests;

/// <summary>An event store holding only quota readings.</summary>
internal sealed class QuotaEventStore : IEventStore
{
    private readonly List<TaskEvent> _events = [];

    public Exception? Failure { get; set; }

    /// <summary>When set, reads wait for it.</summary>
    public Task? Hold { get; set; }

    public void Add(string source, DateTimeOffset at, params QuotaWindowRead[] windows) =>
        _events.Add(new TaskEvent(_events.Count + 1, QuotaLog.StreamId, _events.Count + 1, EventTypes.QuotaRead, at,
            JsonSerializer.SerializeToElement(new QuotaRead(source, windows, at), CapatazJson.Options)));

    public async Task<IReadOnlyList<TaskEvent>> ReadByTypesAsync(
        IReadOnlyCollection<string> types, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        if (Hold is { } hold)
            await hold;
        if (Failure is { } e)
            throw e;
        return _events.Where(x => types.Contains(x.Type) && x.OccurredAt >= from && x.OccurredAt < to).ToList();
    }

    public Task<TaskEvent> AppendAsync<T>(string taskId, string type, T payload, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<TaskEvent> AppendAsync<T>(string streamId, string type, T payload, EventScope scope, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<TaskEvent>> ReadAsync(string taskId, int afterSeq = 0, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<TaskEvent>> ReadJobAsync(string jobId, long afterId = 0, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<string>> ListJobIdsAsync(CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<string>> ListTaskIdsAsync(CancellationToken ct = default) => throw new NotSupportedException();
}

public class QuotaHistoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset WeekReset = Now.AddDays(3);
    private static readonly DateTimeOffset SessionReset = Now.AddHours(2);

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly QuotaEventStore _store = new();

    private Task<double?> NormalAsync(string source, string kind, string? scope, DateTimeOffset? resetsAt) =>
        new QuotaHistory(_store, new FixedTime()).NormalAsync(source, kind, scope, resetsAt, CancellationToken.None);

    private Task<double?> WeekAsync() => NormalAsync("claude", "week", null, WeekReset);

    private Task<double?> SessionAsync() => NormalAsync("claude", "session", null, SessionReset);

    /// <summary>One reading of a past window, <paramref name="off"/> away from the point the current one is at.</summary>
    private void Past(DateTimeOffset reset, double used, TimeSpan off = default, string source = "claude",
        string kind = "week", string? scope = null)
    {
        var remaining = (kind == "week" ? WeekReset : SessionReset) - Now;
        _store.Add(source, reset - remaining + off, new QuotaWindowRead(kind, scope, used, reset));
    }

    private static DateTimeOffset Weeks(int back) => WeekReset.AddDays(-7 * back);

    [Fact]
    public async Task WithoutEvents_ThereIsNoNormal()
    {
        Assert.Null(await WeekAsync());
        Assert.Null(await NormalAsync("claude", "week", null, null));
    }

    [Fact]
    public async Task OneWindow_IsNotEnough()
    {
        Past(Weeks(1), 40);

        Assert.Null(await WeekAsync());
    }

    [Fact]
    public async Task TheLastFourCompleteWindows_AreAveraged()
    {
        for (var back = 1; back <= 4; back++)
        {
            Past(Weeks(back), back * 10);
            // A reading farther from the point of the same window is not the one used.
            Past(Weeks(back), 99, TimeSpan.FromHours(3));
        }
        Past(Weeks(5), 100);
        // The current window is not complete.
        _store.Add("claude", Now, new QuotaWindowRead("week", null, 90, WeekReset));

        Assert.Equal(25, await WeekAsync());
    }

    [Fact]
    public async Task HolesLargerThanTheTolerance_AreNotComparable()
    {
        Past(Weeks(1), 10, TimeSpan.FromHours(12));
        Past(Weeks(2), 90, TimeSpan.FromHours(13));
        Assert.Null(await WeekAsync());

        Past(Weeks(3), 30, TimeSpan.FromHours(-11));
        Assert.Equal(20, await WeekAsync());
    }

    [Fact]
    public async Task FiveHourWindows_TolerateFortyFiveMinutes()
    {
        Past(SessionReset.AddHours(-5), 10, TimeSpan.FromMinutes(45), kind: "session");
        Past(SessionReset.AddHours(-10), 90, TimeSpan.FromMinutes(50), kind: "session");
        Assert.Null(await SessionAsync());

        Past(SessionReset.AddHours(-30), 30, TimeSpan.FromMinutes(-20), kind: "session");
        Assert.Equal(20, await SessionAsync());
    }

    [Fact]
    public async Task ResetTimesThatVaryALittle_AreOneWindow()
    {
        Past(Weeks(1), 10);
        Past(Weeks(1).AddMinutes(-2), 80, TimeSpan.FromHours(1));

        Assert.Null(await WeekAsync());
    }

    [Fact]
    public async Task TimeZonesAndClockChanges_DoNotMoveThePoint()
    {
        var local = TimeSpan.FromHours(-3);
        // A weekly reset at the same wall clock is one hour off across a clock change.
        Past(Weeks(1).AddHours(-1).ToOffset(local), 10);
        Past(Weeks(2).ToOffset(TimeSpan.FromHours(5)), 20);
        Past(Weeks(3).AddHours(1), 30);

        Assert.Equal(20, await NormalAsync("claude", "week", null, WeekReset.ToOffset(local)));
    }

    [Fact]
    public async Task SourcesAndScopes_AreKeptApart()
    {
        Past(Weeks(1), 10);
        Past(Weeks(2), 20);
        Past(Weeks(1), 50, source: "antigravity", scope: "Gemini");
        Past(Weeks(2), 60, source: "antigravity", scope: "Gemini");
        Past(Weeks(1), 70, scope: "Opus");
        Past(Weeks(2), 80, scope: "Opus");

        Assert.Equal(15, await WeekAsync());
        Assert.Equal(55, await NormalAsync("antigravity", "week", "Gemini", WeekReset));
        Assert.Equal(75, await NormalAsync("claude", "week", "Opus", WeekReset));
        Assert.Null(await NormalAsync("codex", "week", null, WeekReset));
    }

    [Fact]
    public async Task CodexWindows_GetTheirLengthFromTheReadings()
    {
        var primary = new QuotaEventStore();
        foreach (var (back, used) in new[] { (5, 10), (10, 20) })
        {
            var reset = SessionReset.AddHours(-back);
            primary.Add("codex", reset.AddHours(-2), new QuotaWindowRead("primary", null, used, reset));
        }
        for (var back = 1; back <= 2; back++)
            _store.Add("codex", Weeks(back).AddDays(-3), new QuotaWindowRead("secondary", null, back * 30, Weeks(back)));

        var history = new QuotaHistory(primary, new FixedTime());
        Assert.Equal(15, await history.NormalAsync("codex", "primary", null, SessionReset, CancellationToken.None));
        Assert.Equal(45, await NormalAsync("codex", "secondary", null, WeekReset));
    }

    [Fact]
    public async Task ADatabaseFailure_GivesNoNormal()
    {
        Past(Weeks(1), 10);
        Past(Weeks(2), 20);
        _store.Failure = new InvalidOperationException("boom");

        Assert.Null(await WeekAsync());
    }
}
