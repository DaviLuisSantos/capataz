using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class RouteSignalsProviderTests
{
    private sealed class StaticUsage(ClaudeUsageStatus? status) : IUsageSource
    {
        public ClaudeUsageStatus? Peek() => status;
    }

    private sealed class EmptyHistory : IWorkerHistory
    {
        public Task<IReadOnlyList<HistorySignal>> GetAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<HistorySignal>>([]);
    }

    [Fact]
    public async Task MatchesAntigravityScopedWindowsByQuotaScopeAndFallsBackToHighestWithoutScope()
    {
        var now = DateTimeOffset.UtcNow;
        var agyStatus = new ClaudeUsageStatus([
            new ClaudeUsageWindow("session", "Gemini", 15, now.AddHours(2), null),
            new ClaudeUsageWindow("week", "Gemini", 82, now.AddDays(3), null),
            new ClaudeUsageWindow("session", "Claude", 40, now.AddHours(2), null),
        ], now);

        var options = new CapatazOptions
        {
            Workers =
            {
                ["agy-gem"] = new WorkerEntryOptions
                {
                    QuotaScope = "Gemini",
                    QuotaSource = "antigravity",
                    Command = new CommandWorkerOptions { Executable = "agy" },
                },
                ["agy-any"] = new WorkerEntryOptions
                {
                    QuotaSource = "antigravity",
                    Command = new CommandWorkerOptions { Executable = "agy" },
                },
            },
        };

        var provider = new RouteSignalsProvider(
            new Dictionary<string, IUsageSource> { ["antigravity"] = new StaticUsage(agyStatus) },
            new EmptyHistory(),
            options);

        var signals = await provider.GetAsync("C:\\repo", CancellationToken.None);

        var gem = Assert.Single(signals.Quotas, q => q.Worker == "agy-gem");
        Assert.Equal(82, gem.UsedPercent);
        Assert.Contains("Gemini", gem.Window);

        var any = Assert.Single(signals.Quotas, q => q.Worker == "agy-any");
        Assert.Equal(82, any.UsedPercent);
    }

    [Fact]
    public async Task KeepsClaudeScopedWindowsExcludedWhenWorkerHasNoQuotaScope()
    {
        var now = DateTimeOffset.UtcNow;
        var claudeStatus = new ClaudeUsageStatus([
            new ClaudeUsageWindow("week", null, 35, now.AddDays(2), null),
            new ClaudeUsageWindow("week", "Sonnet", 95, now.AddDays(2), null),
        ], now);

        var provider = new RouteSignalsProvider(
            new Dictionary<string, IUsageSource> { ["claude"] = new StaticUsage(claudeStatus) },
            new EmptyHistory(),
            new CapatazOptions());

        var signals = await provider.GetAsync("C:\\repo", CancellationToken.None);
        var claude = Assert.Single(signals.Quotas, q => q.Worker == "claude");
        Assert.Equal(35, claude.UsedPercent);
    }
}
