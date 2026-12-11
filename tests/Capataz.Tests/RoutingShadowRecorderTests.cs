using Capataz.Core.Events;
using Capataz.Core.Routing;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public sealed class RoutingShadowRecorderTests
{
    private static WorkerEntry Entry(string n) => new(n, "", WorkerBilling.Subscription, true, true, [], [], 1, null, false, false, false, false);

    private static RouteScoreBreakdown Rank(string w, string? m, string? e, double s) =>
        new(new RouteCandidate(w, m, e, Entry(w), null), 1, 1, 1, 1, 0.1, 0, 0, s, 0.5);

    private static RouteSelectionResult Result(params RouteScoreBreakdown[] r) =>
        new(r.Length > 0, r.FirstOrDefault()?.Candidate, "ok", r, []);

    private static readonly RouteSelectionRequest Req = new(RouteAction.Plan, "/repo", ["claude", "codex"], Attempt: 2);

    private sealed class FakeSelector(Func<RouteSelectionResult> f) : IRouteSelector
    {
        public Task<RouteSelectionResult> SelectAsync(RouteSelectionRequest request, CancellationToken ct) => Task.FromResult(f());
    }

    private sealed class FakeSink : IRouteShadowSink
    {
        public List<RouteShadowComparison> Items = [];
        public Task RecordAsync(RouteShadowComparison c, CancellationToken ct) { Items.Add(c); return Task.CompletedTask; }
    }

    [Fact]
    public void Compare_same_choice_is_not_diverged_and_keeps_top3()
    {
        var res = Result(Rank("claude", "opus", "high", 5), Rank("codex", null, null, 4), Rank("a", null, null, 3), Rank("b", null, null, 2));
        var c = RouteShadow.Compare(Req, res, "j1", "s1", "claude", "opus", "high", true);
        Assert.False(c.Diverged);
        Assert.True(c.Applied);
        Assert.Equal(3, c.Top.Count);
        Assert.Equal("Plan", c.Action);
        Assert.Equal(2, c.Attempt);
    }

    [Fact]
    public void Compare_flags_divergence_by_effort_and_by_no_selection()
    {
        var res = Result(Rank("claude", "opus", "low", 5));
        Assert.True(RouteShadow.Compare(Req, res, null, null, "claude", "opus", "high", false).Diverged);
        var none = new RouteSelectionResult(false, null, "none", [], [], RouteBlockReasons.NoAvailableWorker);
        var c = RouteShadow.Compare(Req, none, null, null, "claude", null, null, false);
        Assert.True(c.Diverged);
        Assert.Equal(RouteBlockReasons.NoAvailableWorker, c.BlockReason);
        Assert.Null(c.SelectedWorker);
    }

    [Fact]
    public void Compare_lists_the_excluded_workers_with_their_reason()
    {
        var res = new RouteSelectionResult(true, null, "ok", [Rank("codex", null, null, 4)],
            [new WorkerExclusion("dsh", WorkerExclusions.CircuitOpen)]);

        var c = RouteShadow.Compare(Req, res, null, null, "codex", null, null, false);

        Assert.Equal(["dsh: circuit_open"], c.Excluded);
    }

    [Fact]
    public async Task TryRecord_records_and_returns_result()
    {
        var sink = new FakeSink();
        var res = Result(Rank("claude", null, null, 5));
        var got = await RouteShadow.TryRecordAsync(new FakeSelector(() => res), sink, Req, "j", null, "claude", null, null, false, default);
        Assert.Same(res, got);
        Assert.Single(sink.Items);
    }

    [Fact]
    public async Task TryRecord_swallows_errors()
    {
        var got = await RouteShadow.TryRecordAsync(new FakeSelector(() => throw new InvalidOperationException()), new FakeSink(), Req,
            "j", null, "claude", null, null, false, default);
        Assert.Null(got);
        Assert.Null(await RouteShadow.TryRecordAsync(null, null, Req, null, null, "x", null, null, false, default));
    }
}
