using System.Text;
using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Microsoft.Extensions.Configuration;

namespace Capataz.Tests;

/// <summary>The explicit worker order (<c>Router.Order</c>) ranks ahead of the cost; it never removes a worker.</summary>
public class ExplicitOrderTests
{
    private static readonly CapatazOptions Options = new() { OpenCode = { Enabled = true } };

    private static List<WorkerEntry> Workers(params string[] names) =>
        names.Select(n => WorkerDefaults.Resolve(n, Options)).ToList();

    private static string[] Rank(IEnumerable<WorkerEntry> workers, RankContext ctx) =>
        ProviderRanking.Rank(workers, ctx).Select(w => w.Name).ToArray();

    private sealed class Health(params string[] unavailable) : IWorkerHealth
    {
        public bool IsAvailable(string worker, string? model = null) => !unavailable.Contains(worker);
        public WorkerHealthStatus GetStatus(string worker, string? model = null) => throw new NotSupportedException();
        public bool TryAcquire(string worker, string? model = null) => IsAvailable(worker);
        public void RecordSuccess(string worker, string? model = null) { }
        public void RecordFailure(string worker, string reason, string? model = null) { }
    }

    private static CapatazOptions Bind(string json)
    {
        var configuration = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();
        var section = configuration.GetSection(CapatazOptions.Section);
        var options = new CapatazOptions();
        section.Bind(options);
        ConfiguredLists.Apply(options, section);
        return options;
    }

    [Fact]
    public void The_configured_order_wins_over_the_cost_rank()
    {
        var workers = Workers("codex", "gemini", "dsh");
        var byCost = Rank(workers, new RankContext());
        var ordered = Rank(workers, new RankContext(Order: ["dsh", "gemini", "codex"]));

        Assert.NotEqual(new[] { "dsh", "gemini", "codex" }, byCost);
        Assert.Equal(new[] { "dsh", "gemini", "codex" }, ordered);
    }

    [Fact]
    public void A_worker_not_listed_goes_after_the_listed_ones()
    {
        var ordered = Rank(Workers("dsh", "codex", "gemini"), new RankContext(Order: ["codex"]));

        Assert.Equal("codex", ordered[0]);
        Assert.Equal(3, ordered.Length);
    }

    [Fact]
    public void An_unavailable_worker_stays_demoted_even_when_listed_first()
    {
        var ordered = Rank(Workers("codex", "gemini"),
            new RankContext(Health: new Health("codex"), Order: ["codex", "gemini"]));

        Assert.Equal(new[] { "gemini", "codex" }, ordered);
    }

    [Fact]
    public void Without_an_order_the_ranking_is_the_legacy_one()
    {
        var workers = Workers("codex", "gemini", "dsh", "claude");

        Assert.Equal(Rank(workers, new RankContext()), Rank(workers, new RankContext(Order: null)));
    }

    [Fact]
    public void Order_matches_names_without_case()
    {
        var ordered = Rank(Workers("codex", "dsh"), new RankContext(Order: ["DSH", "Codex"]));

        Assert.Equal(new[] { "dsh", "codex" }, ordered);
    }

    [Fact]
    public void OrderFor_picks_simple_or_default_and_ignores_empty_lists()
    {
        var router = new RouterOptions();

        Assert.Equal("opencode", router.OrderFor(true)![0]);
        Assert.Equal("gemini", router.OrderFor(false)![0]);
        Assert.Equal("gemini", router.OrderFor(null)![0]);

        router.Order["default"] = [];
        Assert.Null(router.OrderFor(false));
        Assert.NotNull(router.OrderFor(true));

        router.Order.Remove("simple");
        Assert.Null(router.OrderFor(true));
    }

    [Fact]
    public void A_configured_list_replaces_the_default_one()
    {
        var options = Bind("""{"Capataz":{"Router":{"Order":{"default":["codex","dsh"]}}}}""");

        Assert.Equal(new[] { "codex", "dsh" }, options.Router.OrderFor(false));
        // The list that was not configured keeps its default.
        Assert.Equal("opencode", options.Router.OrderFor(true)![0]);
    }

    [Fact]
    public void An_empty_list_turns_the_explicit_order_off()
    {
        var options = Bind("""{"Capataz":{"Router":{"Order":{"default":[]}}}}""");

        Assert.Null(options.Router.OrderFor(false));
        Assert.NotNull(options.Router.OrderFor(true));
    }

    [Fact]
    public void The_advisor_uses_the_router_order_for_the_kind_of_task()
    {
        var workers = Workers("gemini", "opencode", "codex");
        var router = new RouterOptions();
        router.Order["default"] = ["codex", "gemini"];

        var hard = RuleAdvisor.Suggest(
            new AdvisorInput("corrija o deadlock do agendador", null, workers, RouteSignals.Empty, Router: router));
        var simple = RuleAdvisor.Suggest(
            new AdvisorInput("fix the typo in README.md", null, workers, RouteSignals.Empty, Router: router));

        Assert.Equal("codex", hard.Worker);
        Assert.Equal("opencode", simple.Worker);
    }

    [Fact]
    public void The_rule_router_uses_the_router_order()
    {
        var router = new RouterOptions();
        router.Order["default"] = ["codex", "gemini"];

        Assert.Equal("codex",
            RuleRouter.Decide(Workers("gemini", "codex"), "r", "corrija o deadlock do agendador", router: router).Worker);
    }
}
