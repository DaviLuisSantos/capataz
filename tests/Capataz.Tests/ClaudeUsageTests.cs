using Capataz.Tests.Support;
using System.Text.Json;
using Capataz.Core.Budget;

namespace Capataz.Tests;

public class ClaudeUsageTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 25, 15, 0, 0, TimeSpan.Zero);

    private static string Output(string result, int turns = 0) =>
        JsonSerializer.Serialize(new { num_turns = turns, result });

    private const string Report =
        "You are currently using your subscription to power your Claude Code usage\n\n"
        + "Current session: 6% used · resets Nov 25, 4:30pm (America/Sao_Paulo)\n"
        + "Current week (all models): 20% used · resets Dec 1, 11am (America/Sao_Paulo)\n"
        + "Current week (Fable): 13% used · resets Jan 1, 11am (America/Sao_Paulo)\n\n"
        + "Last 24h · 1727 requests\n  42%  Start fresh when you switch tasks";

    [Fact]
    public void Parse_ReadsSessionAndWeeks()
    {
        var (windows, error, billed) = ClaudeUsageReader.Parse(Output(Report), Now);

        Assert.Null(error);
        Assert.False(billed);
        Assert.Equal(["session", "week", "week"], windows.Select(w => w.Kind));
        Assert.Equal([null, null, "Fable"], windows.Select(w => w.Scope));
        Assert.Equal([6d, 20d, 13d], windows.Select(w => w.UsedPercent));
        // Without ICU, Windows does not know IANA ids and the reader takes the machine's zone: expect what it can see.
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById("America/Sao_Paulo", out var found) ? found : TimeZoneInfo.Local;
        DateTimeOffset Utc(int month, int day, int hour, int minute) =>
            new(TimeZoneInfo.ConvertTimeToUtc(new DateTime(2026, month, day, hour, minute, 0), zone), TimeSpan.Zero);
        Assert.Equal(Utc(11, 25, 16, 30), windows[0].ResetsAt);
        Assert.Equal(Utc(12, 1, 11, 0), windows[1].ResetsAt);
        Assert.Equal(2027, windows[2].ResetsAt!.Value.Year);
    }

    [Fact]
    public async Task Reader_CachesAndKeepsLastWindowsOnFailure()
    {
        var time = new ManualTime(Now);
        var calls = 0;
        var answer = Output(Report);
        var reader = Build.ClaudeUsageReader(_ => { calls++; return Task.FromResult(answer); }, time);

        await reader.GetAsync(default);
        await reader.GetAsync(default);
        Assert.Equal(1, calls);

        answer = "not json";
        time.Now += ClaudeUsageReader.CacheFor;
        var stale = await reader.GetAsync(default);
        Assert.Equal(2, calls);
        Assert.NotNull(stale.Error);
        Assert.Equal(3, stale.Windows.Count);
        Assert.Equal(Now, stale.FetchedAt);
    }

    [Fact]
    public async Task Reader_MarksLoginRequiredOnlyWhenTheCliSaysLoggedOut()
    {
        var time = new ManualTime(Now);
        var answer = Output(Report);
        bool? loggedIn = null;
        var asked = 0;
        var reader = Build.ClaudeUsageReader(
            _ => Task.FromResult(answer), time, loggedIn: _ => { asked++; return Task.FromResult(loggedIn); });

        await reader.GetAsync(default);
        answer = "";
        time.Now += ClaudeUsageReader.CacheFor;
        Assert.False((await reader.GetAsync(default)).LoginRequired);

        loggedIn = false;
        time.Now += ClaudeUsageReader.CacheFor;
        var loggedOut = await reader.GetAsync(default);
        Assert.True(loggedOut.LoginRequired);
        Assert.Equal(3, loggedOut.Windows.Count);
        Assert.True(reader.Peek()!.LoginRequired);
        Assert.Equal(2, asked);

        answer = Output(Report);
        time.Now += ClaudeUsageReader.CacheFor;
        Assert.False((await reader.GetAsync(default)).LoginRequired);
        Assert.False(reader.Peek()!.LoginRequired);
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task Reader_StopsAskingWhenTheCallReachesAModel()
    {
        var time = new ManualTime(Now);
        var calls = 0;
        var reader = Build.ClaudeUsageReader(_ => { calls++; return Task.FromResult(Output("hello", turns: 1)); }, time);

        await reader.GetAsync(default);
        time.Now += TimeSpan.FromHours(1);
        var status = await reader.GetAsync(default);

        Assert.Equal(1, calls);
        Assert.NotNull(status.Error);
    }

    [Fact]
    public async Task Peek_ReturnsTheLastValueWithoutWaitingAndRefreshesInTheBackground()
    {
        var time = new ManualTime(Now);
        var calls = 0;
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = Build.ClaudeUsageReader(_ => { Interlocked.Increment(ref calls); return answer.Task; }, time);

        Assert.Null(reader.Peek());
        Assert.Null(reader.Peek());
        answer.SetResult(Output(Report));
        var first = await PeekUntil(reader, s => s is not null);
        Assert.Equal(3, first.Windows.Count);
        Assert.Same(first, reader.Peek());
        Assert.Equal(1, Volatile.Read(ref calls));

        answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        time.Now += ClaudeUsageReader.CacheFor;
        Assert.Same(first, reader.Peek());
        answer.SetException(new InvalidOperationException("falhou"));
        var stale = await PeekUntil(reader, s => s?.Error is not null);
        Assert.Equal("falhou", stale.Error);
        Assert.Equal(3, stale.Windows.Count);
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task Peek_OverlaysANewerTelemetrySnapshotOnTheSessionAndTheWeek()
    {
        var time = new ManualTime(Now);
        var telemetry = new RateLimitTelemetry();
        var reader = Build.ClaudeUsageReader(_ => Task.FromResult(Output(Report)), time, telemetry);
        var polled = await PeekUntil(reader, s => s is not null);

        // No snapshot, or one older than the poll: the poll stands.
        Assert.Same(polled, reader.Peek());
        telemetry.Report(new RateLimitSnapshot("claude", 0.9, 0.5, null, null, Now.AddMinutes(-1)));
        Assert.Same(polled, reader.Peek());

        telemetry.Report(new RateLimitSnapshot("claude", 0.42, 0.55, null, null, Now.AddMinutes(1)));
        var overlaid = reader.Peek()!;
        Assert.Equal([42d, 55d, 13d], overlaid.Windows.Select(w => Math.Round(w.UsedPercent)));
        Assert.Equal(polled.Windows[0].ResetsAt, overlaid.Windows[0].ResetsAt);
        Assert.Equal(polled.FetchedAt, overlaid.FetchedAt);

        // A snapshot with only the 5h window leaves the week as polled; another provider's snapshot is ignored.
        telemetry.Report(new RateLimitSnapshot("claude", 0.1, null, null, null, Now.AddMinutes(2)));
        telemetry.Report(new RateLimitSnapshot("codex", 0.99, 0.99, null, null, Now.AddMinutes(3)));
        Assert.Equal([10d, 20d, 13d], reader.Peek()!.Windows.Select(w => Math.Round(w.UsedPercent)));
    }

    internal static async Task<ClaudeUsageStatus> PeekUntil(IUsageSource source, Func<ClaudeUsageStatus?, bool> done)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var status = source.Peek();
            if (done(status)) return status!;
            await Task.Delay(10, limit.Token);
        }
    }

    internal sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
