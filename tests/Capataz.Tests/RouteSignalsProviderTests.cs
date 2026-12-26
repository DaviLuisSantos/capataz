using Capataz.Tests.Support;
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

        var provider = Build.RouteSignalsProvider(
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

    private sealed class LazyUsage(ClaudeUsageStatus? status) : IUsageSource
    {
        private ClaudeUsageStatus? _read;
        public int Calls;
        public ClaudeUsageStatus? Peek() => _read;
        public Task<ClaudeUsageStatus> GetAsync(CancellationToken ct)
        {
            Calls++;
            _read = status;
            return Task.FromResult(status!);
        }
    }

    private static CapatazOptions AgyOptions(string? scope) => new()
    {
        Workers =
        {
            ["agy-x"] = new WorkerEntryOptions
            {
                QuotaScope = scope,
                QuotaSource = "antigravity",
                Command = new CommandWorkerOptions { Executable = "agy" },
            },
        },
    };

    private static ClaudeUsageStatus GeminiAndShared(DateTimeOffset now) => new([
        new ClaudeUsageWindow("session", "Gemini", 98.5, now.AddHours(2), null),
        new ClaudeUsageWindow("session", "Claude and GPT", 100, now.AddHours(2), null),
    ], now);

    private sealed class TwoAllowances : IUsageSource
    {
        public ClaudeUsageStatus? Peek()
        {
            var (now, week) = (DateTimeOffset.UtcNow, TimeSpan.FromDays(7));
            return new([
                new ClaudeUsageWindow("week", "Gemini", 6, now.AddDays(3), null, week),
                new ClaudeUsageWindow("week", "Claude and GPT", 100, now.AddDays(3), null, week),
            ], now);
        }
    }

    [Fact]
    public async Task An_antigravity_profile_without_a_scope_reads_only_the_allowance_of_its_model()
    {
        var options = new CapatazOptions();
        options.Antigravity.Profiles["agy-gemini"] = new() { Model = "gemini-4-hydrogen-medium" };
        options.Antigravity.Profiles["agy-sonnet"] = new() { Model = "claude-sonnet-5-5-low" };

        var quotas = (await Provider(new TwoAllowances(), options).GetAsync("repo", CancellationToken.None)).Quotas;

        Assert.True(quotas.Single(q => q.Worker == "agy-gemini").UnderPace);
        Assert.Equal(100, quotas.Single(q => q.Worker == "agy-sonnet").UsedPercent);
    }

    private static RouteSignalsProvider Provider(IUsageSource source, CapatazOptions options) =>
        Build.RouteSignalsProvider(new Dictionary<string, IUsageSource> { ["antigravity"] = source }, new EmptyHistory(), options);

    [Fact]
    public async Task ScopeThatMatchesNoWindowUsesTheMostPressedOfAllWindows()
    {
        var signals = await Provider(new StaticUsage(GeminiAndShared(DateTimeOffset.UtcNow)), AgyOptions("agy-gemini"))
            .GetAsync("C:\\repo", CancellationToken.None);

        var q = Assert.Single(signals.Quotas, q => q.Worker == "agy-x");
        Assert.True(q.UsedPercent >= 98.5);
    }

    /// <summary>A week at 91% near its reset presses less for its pace than a fresh session at 88%, but it is the one used up.</summary>
    [Fact]
    public async Task AUsedUpWindowIsReportedEvenWhenAnotherPressesMoreForItsPace()
    {
        var now = DateTimeOffset.UtcNow;
        var status = new ClaudeUsageStatus([
            new ClaudeUsageWindow("week", "Gemini", 91, now.AddHours(1), null, TimeSpan.FromDays(7)),
            new ClaudeUsageWindow("session", "Gemini", 88, now.AddHours(5), null, TimeSpan.FromHours(5)),
        ], now);

        var signals = await Provider(new StaticUsage(status), AgyOptions("gemini")).GetAsync("C:\\repo", CancellationToken.None);

        Assert.Equal(91, Assert.Single(signals.Quotas, q => q.Worker == "agy-x").UsedPercent);
    }

    [Fact]
    public async Task MatchingScopeKeepsOnlyItsOwnWindows()
    {
        var signals = await Provider(new StaticUsage(GeminiAndShared(DateTimeOffset.UtcNow)), AgyOptions("gemini"))
            .GetAsync("C:\\repo", CancellationToken.None);

        Assert.Equal(98.5, Assert.Single(signals.Quotas, q => q.Worker == "agy-x").UsedPercent);
    }

    [Fact]
    public async Task WaitsForTheFirstReadingOfASourceUsedByAScopedWorker()
    {
        var usage = new LazyUsage(GeminiAndShared(DateTimeOffset.UtcNow));

        var signals = await Provider(usage, AgyOptions("gemini")).GetAsync("C:\\repo", CancellationToken.None);

        Assert.Equal(1, usage.Calls);
        Assert.Contains(signals.Quotas, q => q.Worker == "agy-x");
        Assert.True(signals.UnknownQuota is null or { Count: 0 });
    }

    [Fact]
    public async Task FailingSourceMarksItsScopedWorkersAsUnknownQuota()
    {
        var failed = new ClaudeUsageStatus([], DateTimeOffset.UtcNow, "boom");

        var signals = await Provider(new StaticUsage(failed), AgyOptions("gemini")).GetAsync("C:\\repo", CancellationToken.None);

        Assert.Empty(signals.Quotas);
        Assert.Contains("agy-x", signals.UnknownQuota!);
    }

    /// <summary>Right after a start there is no reading yet: claude must not pass as free.</summary>
    [Fact]
    public async Task TheFirstReadingOfClaudeIsAwaited()
    {
        var now = DateTimeOffset.UtcNow;
        var usage = new LazyUsage(new ClaudeUsageStatus([
            new ClaudeUsageWindow("session", null, 10, now.AddHours(2), null),
            new ClaudeUsageWindow("week", null, 91, now.AddDays(2), null),
        ], now));
        var provider = Build.RouteSignalsProvider(
            new Dictionary<string, IUsageSource> { ["claude"] = usage }, new EmptyHistory(), new CapatazOptions());

        var signals = await provider.GetAsync("C:\\repo", CancellationToken.None);

        Assert.Equal(91, Assert.Single(signals.Quotas, q => q.Worker == "claude").UsedPercent);
    }

    [Fact]
    public async Task SourceWithoutScopedWorkersIsNotAwaited()
    {
        var usage = new LazyUsage(GeminiAndShared(DateTimeOffset.UtcNow));

        var signals = await Provider(usage, AgyOptions(null)).GetAsync("C:\\repo", CancellationToken.None);

        Assert.Equal(0, usage.Calls);
        Assert.True(signals.UnknownQuota is null or { Count: 0 });
    }

    [Fact]
    public async Task KeepsClaudeScopedWindowsExcludedWhenWorkerHasNoQuotaScope()
    {
        var now = DateTimeOffset.UtcNow;
        var claudeStatus = new ClaudeUsageStatus([
            new ClaudeUsageWindow("week", null, 35, now.AddDays(2), null),
            new ClaudeUsageWindow("week", "Sonnet", 95, now.AddDays(2), null),
        ], now);

        var provider = Build.RouteSignalsProvider(
            new Dictionary<string, IUsageSource> { ["claude"] = new StaticUsage(claudeStatus) },
            new EmptyHistory(),
            new CapatazOptions());

        var signals = await provider.GetAsync("C:\\repo", CancellationToken.None);
        var claude = Assert.Single(signals.Quotas, q => q.Worker == "claude");
        Assert.Equal(35, claude.UsedPercent);
    }

    [Fact]
    public async Task Emits100PercentForOpenCodeOnlyWhenAllConfiguredFreeModelsAreBlocked()
    {
        var options = new CapatazOptions
        {
            OpenCode = new OpenCodeOptions
            {
                Models = ["opencode/deepseek-v4.1-flash-free", "opencode/big-pickle", "openrouter/google/gemma-4-31b-it:free"],
            },
        };
        var quota = Build.FreeQuotaTracker(Microsoft.Extensions.Options.Options.Create(options));
        quota.RecordAttempt("opencode", "opencode/deepseek-v4.1-flash-free", 0, rateLimited: true, dailyExhausted: true);

        var provider = Build.RouteSignalsProvider(
            new Dictionary<string, IUsageSource>(),
            new EmptyHistory(),
            options,
            freeQuota: quota);

        var partial = await provider.GetAsync("C:\\repo", CancellationToken.None);
        var partialSignal = Assert.Single(partial.Quotas, q => q.Worker == "opencode");
        Assert.True(partialSignal.UsedPercent < 100.0);

        quota.RecordAttempt("opencode", "opencode/big-pickle", 0, rateLimited: true, dailyExhausted: true);
        quota.RecordAttempt("openrouter", "google/gemma-4-31b-it:free", 0, rateLimited: true, dailyExhausted: true);

        var full = await provider.GetAsync("C:\\repo", CancellationToken.None);
        var fullSignal = Assert.Single(full.Quotas, q => q.Worker == "opencode");
        Assert.Equal(100.0, fullSignal.UsedPercent);
    }
}
