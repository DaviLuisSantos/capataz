using System.Diagnostics;
using Capataz.Core;
using Capataz.Core.Approvals;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class ClaudeLiveSessionsTests
{
    private static WorkerSettings Chat(IReadOnlyList<ResolvedMcpServer>? mcp = null, McpApprovalEndpoint? approval = null, string? resume = null) =>
        new(Model: "sonnet", McpServers: mcp, ChatMode: true, McpApproval: approval, ResumeSession: resume, KeepSession: true);

    private static string Fingerprint(WorkerSettings settings, string? mcpPath = null) =>
        ClaudeWorker.LiveFingerprint("claude.exe", "/w",
            ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w", settings, readOnly: true, mcpPath), settings);

    [Fact]
    public void Fingerprint_ignores_what_changes_every_run_but_not_the_servers()
    {
        var memory = new ResolvedMcpServer("memory", "stdio", Command: "mem.exe");
        var a = Fingerprint(Chat([memory], new McpApprovalEndpoint("http://x/a", "secret-1")), "/tmp/a.json");
        var b = Fingerprint(Chat([memory], new McpApprovalEndpoint("http://x/a", "secret-2"), resume: "s1"), "/tmp/b.json");
        Assert.Equal(a, b);

        Assert.NotEqual(a, Fingerprint(Chat([memory, new ResolvedMcpServer("vault", "http", Url: "http://v")],
            new McpApprovalEndpoint("http://x/a", "secret-1")), "/tmp/a.json"));
        Assert.NotEqual(a, Fingerprint(Chat([memory]), "/tmp/a.json"));
    }

    [Fact]
    public void An_adopted_secret_outlives_the_run_that_created_it()
    {
        var broker = new McpApprovalBroker(null!, TimeProvider.System);
        var first = broker.Begin("job-1");
        var token = first.Token;
        var adopted = broker.Adopt(token, "job-2");
        first.Dispose();
        Assert.True(broker.IsKnown(token));
        adopted.Dispose();
        Assert.False(broker.IsKnown(token));
    }

    [Fact]
    public async Task A_parked_process_is_taken_once_with_its_fingerprint_and_closed_when_idle()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var live = new ClaudeLiveSessions(TimeProvider.System);
        var p = live.Start(new ProcessStartInfo("cmd.exe") { WorkingDirectory = Path.GetTempPath() }, "fp", null, null);

        live.Park("s1", p, TimeSpan.FromMinutes(5));
        Assert.Null(live.Take("s2", "fp"));
        Assert.Same(p, live.Take("s1", "fp"));
        Assert.Null(live.Take("s1", "fp"));

        // Another fingerprint: the process is not handed out and is closed.
        live.Park("s1", p, TimeSpan.FromMinutes(5));
        Assert.Null(live.Take("s1", "other"));
        Assert.False(p.IsAlive);

        var q = live.Start(new ProcessStartInfo("cmd.exe") { WorkingDirectory = Path.GetTempPath() }, "fp", null, null);
        live.Park("s3", q, TimeSpan.FromMilliseconds(50));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (live.IdleCount > 0 || q.IsAlive)
            await Task.Delay(10, limit.Token);
        Assert.Equal(2, live.ProcessesStarted);
    }

    [Fact]
    public async Task A_warmed_process_with_the_same_fingerprint_goes_to_the_first_turn()
    {
        await using var live = new ClaudeLiveSessions(new WarmClock());
        var started = 0;
        ClaudeLiveProcess Start() { started++; return ClaudeLiveProcess.Detached("fp"); }

        Assert.True(live.Warm("w1", "fp", Start, ClaudeLiveSessions.WarmIdle));
        // The same request again starts nothing.
        Assert.False(live.Warm("w1", "fp", Start, ClaudeLiveSessions.WarmIdle));
        Assert.Equal(1, started);
        Assert.Equal(1, live.WarmCount);

        // Another workspace does not take it.
        Assert.Null(live.TakeWarm("w2", "fp"));
        var taken = live.TakeWarm("w1", "fp");
        Assert.NotNull(taken);
        Assert.True(taken.IsAlive);
        Assert.Equal(0, live.WarmCount);
        Assert.Null(live.TakeWarm("w1", "fp"));
    }

    [Fact]
    public async Task A_warmed_process_with_another_fingerprint_is_discarded()
    {
        await using var live = new ClaudeLiveSessions(new WarmClock());
        var first = ClaudeLiveProcess.Detached("fp");
        Assert.True(live.Warm("w1", "fp", () => first, ClaudeLiveSessions.WarmIdle));

        Assert.Null(live.TakeWarm("w1", "other"));
        Assert.False(first.IsAlive);
        Assert.Equal(0, live.WarmCount);

        // At most one per workspace: a different fingerprint replaces the one kept.
        var second = ClaudeLiveProcess.Detached("fp");
        var third = ClaudeLiveProcess.Detached("fp2");
        Assert.True(live.Warm("w1", "fp", () => second, ClaudeLiveSessions.WarmIdle));
        Assert.True(live.Warm("w1", "fp2", () => third, ClaudeLiveSessions.WarmIdle));
        Assert.False(second.IsAlive);
        Assert.True(third.IsAlive);
        Assert.Equal(1, live.WarmCount);
    }

    [Fact]
    public async Task A_warmed_process_that_is_not_used_dies_after_120_seconds()
    {
        var clock = new WarmClock();
        await using var live = new ClaudeLiveSessions(clock);
        var process = ClaudeLiveProcess.Detached("fp");
        Assert.True(live.Warm("w1", "fp", () => process, ClaudeLiveSessions.WarmIdle));

        clock.Advance(TimeSpan.FromSeconds(119));
        for (var i = 0; i < 50; i++) await Task.Yield();
        Assert.True(process.IsAlive);

        clock.Advance(TimeSpan.FromSeconds(1));
        for (var i = 0; i < 1000 && process.IsAlive; i++) await Task.Yield();
        Assert.False(process.IsAlive);
        Assert.Equal(0, live.WarmCount);
        Assert.Null(live.TakeWarm("w1", "fp"));
    }

    [Fact]
    public async Task A_failure_to_warm_is_not_reported_and_leaves_nothing_kept()
    {
        await using var live = new ClaudeLiveSessions(new WarmClock());
        Assert.False(live.Warm("w1", "fp", () => throw new InvalidOperationException("no claude"), ClaudeLiveSessions.WarmIdle));
        Assert.Equal(0, live.WarmCount);
        Assert.Null(live.TakeWarm("w1", "fp"));
    }

    /// <summary>A clock whose timers fire only when the test advances it.</summary>
    private sealed class WarmClock : TimeProvider
    {
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(callback, state, _now + dueTime);
            lock (_timers) _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            _now += by;
            FakeTimer[] due;
            lock (_timers) due = [.. _timers.Where(t => !t.Done && t.Due <= _now)];
            foreach (var t in due) t.Fire();
        }

        private sealed class FakeTimer(TimerCallback callback, object? state, DateTimeOffset due) : ITimer
        {
            public DateTimeOffset Due { get; } = due;
            public bool Done { get; private set; }

            public void Fire()
            {
                if (Done) return;
                Done = true;
                callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() => Done = true;
            public ValueTask DisposeAsync() { Done = true; return ValueTask.CompletedTask; }
        }
    }

    /// <summary>Real `claude`: the second message of a conversation goes to the process that answered the first.</summary>
    [BenchFact]
    public async Task Real_claude_answers_the_next_message_in_the_same_process()
    {
        await using var live = new ClaudeLiveSessions(TimeProvider.System);
        var worker = Build.ClaudeWorker(new ClaudeWorkerOptions(), live: live);
        var dir = Directory.CreateTempSubdirectory("capataz-live-").FullName;
        Task<WorkerResult> Ask(string text, string? resume) =>
            worker.RunAsync(dir, text, TimeSpan.FromMinutes(2), _ => ValueTask.CompletedTask, CancellationToken.None, Chat(resume: resume));

        var first = await Ask("Responda só: um", null);
        Assert.Equal(0, first.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(first.SessionId));
        var second = await Ask("Responda só: dois", first.SessionId);
        Assert.Equal(0, second.ExitCode);
        Assert.Contains("dois", second.FinalMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, live.ProcessesStarted);
        Assert.True(second.Duration < first.Duration, $"first {first.Duration}, second {second.Duration}");
    }
}
