using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>What the router is told about quotas and history, from fake sources.</summary>
public sealed class RouteSignalsTests
{
    private static readonly DateTimeOffset Reset = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class FakeUsage(ClaudeUsageStatus? status) : IUsageSource
    {
        public ClaudeUsageStatus? Peek() => status;
    }

    private sealed class FakeHistory(Func<string, IReadOnlyList<HistorySignal>> read) : IWorkerHistory
    {
        public Task<IReadOnlyList<HistorySignal>> GetAsync(string repoPath, CancellationToken ct) => Task.FromResult(read(repoPath));
    }

    private static FakeUsage Usage(params ClaudeUsageWindow[] windows) => new(new ClaudeUsageStatus(windows, Reset));

    [Fact]
    public async Task Reports_the_most_used_window_without_a_scope_and_the_history_of_the_repository()
    {
        var claude = Usage(
            new ClaudeUsageWindow("session", null, 10, null, null),
            new ClaudeUsageWindow("week", null, 40, Reset, null),
            new ClaudeUsageWindow("week", "Opus", 99, null, null));
        var codex = Usage(
            new ClaudeUsageWindow("primary", null, 20, null, "5 horas"),
            new ClaudeUsageWindow("secondary", null, 77, Reset, "30 dias"));
        var run = new HistorySignal("dsh", false, true, 4, 3, 1000);
        string? asked = null;
        var provider = Build.RouteSignalsProvider(claude, codex, new FakeHistory(repo => { asked = repo; return [run]; }));

        var signals = await provider.GetAsync("C:/repo", default);

        Assert.Equal(
            [new QuotaSignal("claude", 40, "week", Reset), new QuotaSignal("codex", 77, "30 dias", Reset)],
            signals.Quotas);
        Assert.Equal([run], signals.History);
        Assert.Equal("C:/repo", asked);
    }

    [Fact]
    public async Task A_source_without_a_reading_gives_no_quota()
    {
        var provider = Build.RouteSignalsProvider(
            new FakeUsage(null),
            new FakeUsage(new ClaudeUsageStatus([], Reset, "falhou")),
            new FakeHistory(_ => []));

        var signals = await provider.GetAsync("C:/repo", default);

        Assert.Empty(signals.Quotas);
        Assert.Empty(signals.History);
    }

    [Fact]
    public async Task A_failing_history_keeps_the_quotas()
    {
        var provider = Build.RouteSignalsProvider(
            new FakeUsage(null),
            Usage(new ClaudeUsageWindow("primary", null, 95, null, null)),
            new FakeHistory(_ => throw new InvalidOperationException("sem banco")));

        var signals = await provider.GetAsync("C:/repo", default);

        Assert.Equal(new QuotaSignal("codex", 95, "primary", null), Assert.Single(signals.Quotas));
        Assert.Empty(signals.History);
    }

    [Fact]
    public async Task Every_worker_with_a_quota_source_gets_the_quota_of_that_source()
    {
        var options = new CapatazOptions();
        options.Workers["extra"] = new WorkerEntryOptions { QuotaSource = "codex" };
        options.Workers["free"] = new WorkerEntryOptions();
        var sources = new Dictionary<string, IUsageSource>
        {
            ["claude"] = new FakeUsage(null),
            ["codex"] = Usage(new ClaudeUsageWindow("primary", null, 60, Reset, "30 dias")),
        };
        var provider = Build.RouteSignalsProvider(sources, new FakeHistory(_ => []), options);

        var signals = await provider.GetAsync("C:/repo", default);

        Assert.Equal(
            [new QuotaSignal("codex", 60, "30 dias", Reset), new QuotaSignal("extra", 60, "30 dias", Reset)],
            signals.Quotas);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_server_provides_the_signals_without_running_the_real_clis()
    {
        using var factory = new CapatazFactory();
        using var client = factory.CreateClient();

        var provider = factory.Services.GetRequiredService<IRouteSignals>();
        var signals = await provider.GetAsync(factory.DataDirectory, default);

        Assert.IsType<RouteSignalsProvider>(provider);
        // No subscription readings without the real CLIs; only the (zero) free-tier signals come back (FF-T06).
        Assert.All(signals.Quotas, q => Assert.True(q.Worker is "openrouter" or "gemini" or "opencode"));
        Assert.DoesNotContain(signals.Quotas, q => q.Worker is "claude" or "codex");
        Assert.Empty(signals.History);
    }
}
