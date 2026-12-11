using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Xunit;

namespace Capataz.Tests;

public class ProviderRankingTests
{
    private static WorkerEntry W(string name, int rank, WorkerBilling billing = WorkerBilling.Subscription, bool needsPlan = false,
        bool direct = false, string? quotaSource = null) =>
        new(name, name, billing, true, true, [], [], rank, quotaSource, needsPlan, direct, false, false);

    private static readonly DateTimeOffset Peak = new(2026, 12, 9, 7, 0, 0, TimeSpan.Zero); // Wednesday, inside 06-10 UTC
    private static readonly DateTimeOffset OffPeak = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private sealed class Health(params string[] down) : IWorkerHealth
    {
        public bool IsAvailable(string worker, string? model = null) => !down.Contains(worker, StringComparer.OrdinalIgnoreCase);
        public WorkerHealthStatus GetStatus(string worker, string? model = null) => new(worker, IsAvailable(worker), 0, null, null, model);
        public bool TryAcquire(string worker, string? model = null) => IsAvailable(worker);
        public void RecordSuccess(string worker, string? model = null) { }
        public void RecordFailure(string worker, string reason, string? model = null) { }
    }

    [Fact]
    public void PeakMultipliesOnlyDsh()
    {
        var ctx = new RankContext(DshPrice: new ModelPrice(), At: Peak);
        Assert.Equal(20, ProviderRanking.EffectiveCost(W("dsh", 10, WorkerBilling.Money), ctx));
        Assert.Equal(10, ProviderRanking.EffectiveCost(W("gemini", 10, WorkerBilling.Money), ctx));
        Assert.Equal(10, ProviderRanking.EffectiveCost(W("dsh", 10, WorkerBilling.Money), ctx with { At = OffPeak }));
    }

    [Fact]
    public void NeedsPlanIsPenalizedAndDshFallsBehindCodex()
    {
        var ctx = new RankContext();
        var ranked = ProviderRanking.Rank([W("dsh", 10, WorkerBilling.Money, needsPlan: true), W("codex", 20)], ctx);
        Assert.Equal(["codex", "dsh"], ranked.Select(w => w.Name));
        Assert.Equal(50, ProviderRanking.EffectiveCost(W("dsh", 10, needsPlan: true), ctx));
    }

    [Fact]
    public void PlanSkipSignalsRemovesThePenalty()
    {
        var ctx = new RankContext(PlanSkipSignals: true);
        var ranked = ProviderRanking.Rank([W("codex", 20), W("dsh", 10, WorkerBilling.Money, needsPlan: true)], ctx);
        Assert.Equal(["dsh", "codex"], ranked.Select(w => w.Name));
    }

    [Fact]
    public void DirectGoesLast()
    {
        var ranked = ProviderRanking.Rank([W("direct", 1, direct: true), W("codex", 20)], new RankContext());
        Assert.Equal(["codex", "direct"], ranked.Select(w => w.Name));
        ranked = ProviderRanking.Rank([W("direct", 1, direct: true), W("codex", 20)], new RankContext(PreferNonDirect: false));
        Assert.Equal(["direct", "codex"], ranked.Select(w => w.Name));
    }

    [Fact]
    public void UnavailableWorkerGoesAfterAvailableOnes()
    {
        var ranked = ProviderRanking.Rank([W("cheap", 1), W("codex", 20)], new RankContext(Health: new Health("cheap")));
        Assert.Equal(["codex", "cheap"], ranked.Select(w => w.Name));
    }

    [Fact]
    public void PreferIdleFavorsIdleQuota()
    {
        var quotas = new[] { new QuotaSignal("codex", 10, "5h", null, UnderPace: true) };
        var workers = new[] { W("cheap", 1, quotaSource: "cheap"), W("codex", 20, quotaSource: "codex") };
        Assert.Equal(["codex", "cheap"], ProviderRanking.Rank(workers, new RankContext(Quotas: quotas, PreferIdle: true)).Select(w => w.Name));
        Assert.Equal(["cheap", "codex"], ProviderRanking.Rank(workers, new RankContext(Quotas: quotas)).Select(w => w.Name));
    }
}
