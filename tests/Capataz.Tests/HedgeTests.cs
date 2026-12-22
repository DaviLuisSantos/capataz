using Capataz.Core;
using Capataz.Core.Completions;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>A clock whose timers fire only when the test moves it.</summary>
internal sealed class ManualTimers : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private TimeSpan _now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (_gate)
            return _now.Ticks;
    }

    public override DateTimeOffset GetUtcNow() =>
        new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero).AddTicks(GetTimestamp());

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, () => callback(state));
        timer.Change(dueTime, period);
        lock (_gate)
            _timers.Add(timer);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        List<ManualTimer> due;
        lock (_gate)
        {
            _now += by;
            due = [.. _timers.Where(t => t.Due <= _now)];
            foreach (var timer in due)
                timer.Due = null;
        }
        foreach (var timer in due)
            timer.Fire();
    }

    private sealed class ManualTimer(ManualTimers owner, Action fire) : ITimer
    {
        public TimeSpan? Due { get; set; }

        public void Fire() => fire();

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
            return true;
        }

        public void Dispose()
        {
            lock (owner._gate)
                owner._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

public sealed class HedgeTests
{
    private static readonly TimeSpan After = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(20);

    /// <summary>An attempt that ends only when the test answers it or the hedge cancels it.</summary>
    private sealed class Attempt
    {
        private readonly TaskCompletionSource<string> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool HasStarted => _started.Task.IsCompleted;
        public Task Started => _started.Task.WaitAsync(TestTimeout);
        public Task Cancelled => _cancelled.Task.WaitAsync(TestTimeout);

        public void Answer(string value) => _answer.SetResult(value);

        public async Task<string> RunAsync(CancellationToken ct)
        {
            _started.SetResult();
            try
            {
                return await _answer.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                _cancelled.SetResult();
                throw;
            }
        }
    }

    private static Task<string> Run(TimeProvider time, params Attempt[] attempts) =>
        Hedge.RunAsync([.. attempts.Select(a => (Func<CancellationToken, Task<string>>)a.RunAsync)],
            After, r => r.StartsWith("good", StringComparison.Ordinal), time, CancellationToken.None);

    [Fact]
    public async Task The_second_attempt_starts_after_the_delay()
    {
        var time = new ManualTimers();
        Attempt first = new(), second = new();
        var run = Run(time, first, second);

        time.Advance(After - TimeSpan.FromSeconds(1));
        Assert.True(first.HasStarted);
        Assert.False(second.HasStarted);

        time.Advance(TimeSpan.FromSeconds(1));
        await second.Started;
        second.Answer("good second");
        Assert.Equal("good second", await run.WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task The_first_good_result_wins_and_the_other_is_cancelled()
    {
        var time = new ManualTimers();
        Attempt first = new(), second = new();
        var run = Run(time, first, second);
        time.Advance(After);
        await second.Started;

        first.Answer("good first");

        Assert.Equal("good first", await run.WaitAsync(TestTimeout));
        await second.Cancelled;
    }

    [Fact]
    public async Task A_bad_first_result_starts_the_second_at_once()
    {
        Attempt first = new(), second = new();
        var run = Run(new ManualTimers(), first, second); // the clock never moves

        first.Answer("bad");
        await second.Started;
        second.Answer("good second");

        Assert.Equal("good second", await run.WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task With_no_good_result_the_last_one_is_returned()
    {
        Attempt first = new(), second = new();
        var run = Run(new ManualTimers(), first, second);

        first.Answer("bad first");
        await second.Started;
        second.Answer("bad second");

        Assert.Equal("bad second", await run.WaitAsync(TestTimeout));
    }

    /// <summary>A provider that answers with the given text, or only ends when it is cancelled.</summary>
    private sealed class FakeCompletion(string name, string? answer) : ITextCompletion
    {
        public string Name => name;
        public bool IsAvailable => true;

        public async Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct)
        {
            if (answer is null)
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new TextCompletionResult(true, answer, null, 0m, null, answer);
        }
    }

    [Fact]
    public async Task A_slow_router_provider_gives_way_to_the_next_and_is_recorded_as_cancelled()
    {
        var catalog = Build.WorkerCatalog(
            new WorkerRegistry(new[] { "dsh", "codex" }.Select(n => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = n }))),
            Options.Create(new CapatazOptions()), null, null);
        const string valid =
            "{\"question\":false,\"worker\":\"codex\",\"plan\":false,\"confident\":true,\"reason\":\"direct change\"}";
        var router = new ClaudeRouter(
            new RouterOptions { Providers = ["ollama", "gemini"] }, catalog, Build.ModelPolicy(budget: null!, catalog: catalog),
            budget: null!, signals: null!, gemini: null!,
            new TextCompletionRegistry([new FakeCompletion("ollama", null), new FakeCompletion("gemini", valid)]),
            hedge: new HedgeOptions { AfterSeconds = 0 }, isPaid: _ => false);

        var decision = await router.DecideAsync(
            new RouteRequest("Fix bug in App.cs", "/repo", ["dsh", "codex"], false), CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal("gemini", decision.Source);
        Assert.Equal(["ollama", "gemini"], decision.Attempts!.Select(a => a.Provider));
        Assert.Contains("cancelled", decision.Attempts![0].Error);
        Assert.Null(decision.Attempts[1].Error);
    }

    [Fact]
    public void A_provider_is_paid_by_what_the_configuration_lets_it_call()
    {
        var free = new CapatazOptions { Gemini = new GeminiOptions { FreeTierOnly = true } };
        var paid = new CapatazOptions { OpenRouter = new OpenRouterOptions { CriticModel = "vendor/model" } };

        Assert.Equal(["claude", "codex", "dsh"], Providers.Where(p => Hedge.IsPaid(p, free)));
        Assert.Equal(["claude", "codex", "dsh", "gemini", "openrouter"], Providers.Where(p => Hedge.IsPaid(p, paid)));
    }

    private static readonly string[] Providers = ["claude", "codex", "dsh", "gemini", "openrouter", "ollama"];

    [Fact]
    public async Task An_http_reserve_does_not_wait_for_a_process_slot()
    {
        var options = new CapatazOptions
        {
            Ollama = new OllamaOptions { Enabled = true, Model = "qwen3:8b" },
            OpenRouter = new OpenRouterOptions { Enabled = true, Models = ["vendor/model:free"] },
            Critic = new CriticOptions { Enabled = true, Provider = "ollama", FallbackProvider = "openrouter" },
            Hedge = new HedgeOptions { AfterSeconds = 0 },
        };
        var slots = new ProcessSlots(1);
        using var busy = await slots.AcquireAsync(CancellationToken.None);
        var critic = Build.DiffCritic(
            Options.Create(options), slots: slots, ollama: new SilentOllama(), openRouter: new ApprovingOpenRouter());

        var review = await critic.ReviewAsync(
            new CriticRequest("/repo", "Fix bug", "diff --git a/a.cs b/a.cs\n+x\n", "codex"), CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal("openrouter", review!.Provider);
    }

    private sealed class SilentOllama : IOllamaClient
    {
        public bool IsEnabled => true;
        public string Model => "qwen3:8b";

        public async Task<OllamaResponse> ChatAsync(
            string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null, bool? think = null)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class ApprovingOpenRouter : IOpenRouterClient
    {
        public bool IsEnabled => true;
        public string Model => "vendor/model:free";

        public Task<OpenRouterResponse> ChatAsync(
            string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null,
            Func<string, ValueTask>? onDelta = null) =>
            Task.FromResult(new OpenRouterResponse("{\"approved\":true,\"summary\":\"ok\",\"findings\":[]}", null, 1, Model, null, false));
    }

    private sealed class RecordingHealth : IWorkerHealth
    {
        public List<string> Failures { get; } = [];

        public bool IsAvailable(string worker, string? model = null) => true;
        public WorkerHealthStatus GetStatus(string worker, string? model = null) => new(worker, true, 0, null, null);
        public bool TryAcquire(string worker, string? model = null) => true;
        public void RecordSuccess(string worker, string? model = null) { }
        public void RecordFailure(string worker, string reason, string? model = null) => Failures.Add(worker);
    }

    [Fact]
    public async Task A_slow_critic_gives_way_to_the_reserve_without_a_health_failure()
    {
        var options = new CapatazOptions
        {
            Ollama = new OllamaOptions { Enabled = true, Model = "qwen3:8b" },
            OpenRouter = new OpenRouterOptions { Enabled = true, Models = ["vendor/model:free"] },
            Critic = new CriticOptions { Enabled = true, Provider = "ollama", FallbackProvider = "openrouter" },
            Hedge = new HedgeOptions { AfterSeconds = 0 },
        };
        var health = new RecordingHealth();
        var critic = Build.DiffCritic(
            Options.Create(options), health: health, ollama: new SilentOllama(), openRouter: new ApprovingOpenRouter());

        var review = await critic.ReviewAsync(
            new CriticRequest("/repo", "Fix bug", "diff --git a/a.cs b/a.cs\n+x\n", "codex"), CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal("openrouter", review!.Provider);
        Assert.Empty(health.Failures);
    }
}
