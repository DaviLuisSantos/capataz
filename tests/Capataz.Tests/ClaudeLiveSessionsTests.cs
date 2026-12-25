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
    public async Task Session_totals_drop_the_oldest_past_the_limit_and_outlive_forget()
    {
        await using var live = new ClaudeLiveSessions(TimeProvider.System);
        for (var i = 0; i <= 1000; i++) live.RecordTotal($"s{i}", i + 1);
        live.Forget("s1");

        Assert.Equal(0m, live.TotalOf("s0"));
        Assert.Equal(2m, live.TotalOf("s1"));
        Assert.Equal(1001m, live.TotalOf("s1000"));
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

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_live_task_edits_and_takes_a_correction_without_a_restart()
    {
        await using var task = await FakeTask.StartAsync();
        using var run = new CancellationTokenSource();
        var steering = new WorkerSteering();
        steering.BeginRun(run);

        var running = task.RunAsync(steering, run.Token);
        await task.AcceptedAsync(steering, running);
        Assert.Equal(SteerMethods.TurnInterrupt, steering.Post("use B"));
        var result = await running;

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("done", result.FinalMessage);
        Assert.False(run.IsCancellationRequested);
        Assert.False(steering.EndRun());
        // Both turns count, and the cost of the process is not added twice.
        Assert.Equal(30, result.Tokens!.InputTokens);
        Assert.Equal(12, result.Tokens.OutputTokens);
        Assert.Equal(0.25m, result.EstimatedCostUsd);

        var received = await File.ReadAllLinesAsync(task.Received);
        Assert.Equal(3, received.Length);
        Assert.Contains("Fix it", received[0]);
        Assert.Contains("only edit files", received[0]);
        Assert.Contains("interrupt", received[1]);
        Assert.Contains("use B", received[2]);
        // The parked process was the one of a task that edits: the same fingerprint, and it is parked again.
        Assert.Equal(1, task.Live.ProcessesStarted);
        Assert.Equal(1, task.Live.IdleCount);

        task.Worker.ForgetSession("s1");

        Assert.Equal(0, task.Live.IdleCount);
        Assert.False(task.Process.IsAlive);
        Directory.Delete(task.Work, recursive: true);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_process_that_dies_on_the_interrupt_leaves_the_correction_to_a_restart()
    {
        await using var task = await FakeTask.StartAsync(dieOnInterrupt: true);
        using var run = new CancellationTokenSource();
        var steering = new WorkerSteering();
        steering.BeginRun(run);

        var running = task.RunAsync(steering, run.Token);
        await task.AcceptedAsync(steering, running);
        steering.Post("use B");
        var result = await running;

        Assert.True(result.Cancelled);
        Assert.True(steering.EndRun());
        using var next = new CancellationTokenSource();
        Assert.Equal(["use B"], steering.BeginRun(next));
    }

    /// <summary>A task run whose live process is a node script, parked as the session <c>s1</c> the run resumes.</summary>
    private sealed class FakeTask : IAsyncDisposable
    {
        // The first message gets no answer until the interrupt; the next one is answered.
        private const string Script = """
            import fs from 'node:fs';
            import readline from 'node:readline';
            const die = process.argv[3] === 'die';
            const say = m => process.stdout.write(JSON.stringify(m) + '\n');
            const result = (error, text, input, output, cost) => say({ type: 'result', is_error: error, result: text,
              session_id: 's1', total_cost_usd: cost, usage: { input_tokens: input, output_tokens: output } });
            let messages = 0;
            readline.createInterface({ input: process.stdin }).on('line', line => {
              fs.appendFileSync(process.argv[2], line + '\n');
              const m = JSON.parse(line);
              if (m.type === 'control_request') {
                if (die) process.exit(1);
                say({ type: 'control_response', response: { subtype: 'success', request_id: m.request_id } });
                result(true, 'interrupted', 10, 5, 0.10);
              } else if (++messages > 1) result(false, 'done', 20, 7, 0.25);
            });
            """;

        private readonly TempDir _dir;
        private readonly WorkerSettings _settings = new(KeepSession: true, ResumeSession: "s1");

        private FakeTask(TempDir dir, ClaudeLiveSessions live, ClaudeWorker worker, ClaudeLiveProcess process)
        {
            (_dir, Live, Worker, Process) = (dir, live, worker, process);
        }

        public ClaudeLiveSessions Live { get; }
        public ClaudeWorker Worker { get; }
        public ClaudeLiveProcess Process { get; }
        public string Work => Path.Combine(_dir.Path, "work");
        public string Received => Path.Combine(_dir.Path, "received.jsonl");

        public static async Task<FakeTask> StartAsync(bool dieOnInterrupt = false)
        {
            var node = ExecutableResolver.Resolve("node") ?? throw new InvalidOperationException("node is not on PATH");
            var dir = new TempDir("capataz-claude-live");
            var work = Directory.CreateDirectory(Path.Combine(dir.Path, "work")).FullName;
            var script = Path.Combine(dir.Path, "fake-claude.mjs");
            await File.WriteAllTextAsync(script, Script);

            var live = new ClaudeLiveSessions(TimeProvider.System);
            var options = new ClaudeWorkerOptions { Executable = node };
            var settings = new WorkerSettings(KeepSession: true);
            var real = RealPath.Resolve(work);
            var fingerprint = ClaudeWorker.LiveFingerprint(node, real,
                ClaudeWorker.BuildArguments(options, real, settings, readOnly: false), settings);
            var psi = new ProcessStartInfo(node) { WorkingDirectory = work };
            psi.ArgumentList.Add(script);
            psi.ArgumentList.Add(Path.Combine(dir.Path, "received.jsonl"));
            if (dieOnInterrupt) psi.ArgumentList.Add("die");
            var process = live.Start(psi, fingerprint, null, null);
            live.Park("s1", process, TimeSpan.FromMinutes(5));
            return new FakeTask(dir, live, Build.ClaudeWorker(options, live: live), process);
        }

        public Task<WorkerResult> RunAsync(WorkerSteering steering, CancellationToken ct) => Worker.RunAsync(
            Work, "Fix it", TimeSpan.FromSeconds(30), _ => ValueTask.CompletedTask, ct, _settings with { Steering = steering });

        /// <summary>Waits until the prompt is in flight and the worker takes corrections.</summary>
        public async Task AcceptedAsync(WorkerSteering steering, Task running)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (steering.AcceptedMethod is null)
            {
                Assert.False(running.IsCompleted, "the run ended before taking corrections");
                await Task.Delay(10, limit.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Live.DisposeAsync();
            _dir.Dispose();
        }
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
