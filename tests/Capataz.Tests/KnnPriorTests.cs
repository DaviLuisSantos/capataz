using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class KnnPriorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    private static double Cos(ITaskEmbedder embedder, string a, string b) =>
        HashedTextEmbedder.Similarity(embedder.Embed(a), embedder.Embed(b));

    private static ArmObservation Run(string arm, string prompt, bool success, string kind = "change", string repo = "repo",
        DateTimeOffset? at = null)
    {
        var (worker, model) = ArmIds.Parse(arm);
        return new ArmObservation(arm, worker, model, kind, repo, success, null, 1000, at ?? Now.AddDays(-1), prompt);
    }

    // Embedder

    [Fact]
    public void The_embedding_is_deterministic_and_normalized()
    {
        const string text = "Corrigir o bug de login quando a senha está vazia";
        var a = new HashedTextEmbedder().Embed(text);
        var b = new HashedTextEmbedder().Embed(text);

        Assert.Equal(HashedTextEmbedder.DefaultDimension, a.Length);
        Assert.Equal(a, b);
        Assert.Equal(1, Math.Sqrt(a.Sum(x => (double)x * x)), 5);
        Assert.All(new HashedTextEmbedder().Embed("  , . de a o  "), x => Assert.Equal(0, x));
    }

    [Fact]
    public void Accents_and_case_do_not_matter()
    {
        var embedder = HashedTextEmbedder.Default;

        Assert.Equal(1, Cos(embedder, "Função de validação", "funcao DE VALIDACAO"), 5);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Paraphrases_are_closer_than_unrelated_tasks(bool fitted)
    {
        string[] corpus =
        [
            "Corrigir o bug de login quando a senha está vazia",
            "Consertar erro no login com senha vazia",
            "Adicionar um gráfico de barras com as vendas mensais no dashboard",
            "Fix the null reference in the payment retry handler",
            "Fix NullReferenceException when the payment handler retries",
            "Write a README section about installing the CLI on Linux",
        ];
        ITaskEmbedder embedder = fitted ? HashedTextEmbedder.Default.Fit(corpus) : HashedTextEmbedder.Default;

        var ptParaphrase = Cos(embedder, corpus[0], corpus[1]);
        var enParaphrase = Cos(embedder, corpus[3], corpus[4]);

        Assert.True(ptParaphrase > Cos(embedder, corpus[0], corpus[2]), $"pt {ptParaphrase}");
        Assert.True(ptParaphrase > Cos(embedder, corpus[0], corpus[5]));
        Assert.True(enParaphrase > Cos(embedder, corpus[3], corpus[5]), $"en {enParaphrase}");
        Assert.True(enParaphrase > Cos(embedder, corpus[3], corpus[2]));
        Assert.True(ptParaphrase > 0.2 && enParaphrase > 0.2);
    }

    [Fact]
    public void Fitting_lowers_the_weight_of_shared_boilerplate()
    {
        const string boilerplate = "You are implementing one subtask of a larger job. Do only this one. ";
        string[] corpus =
        [
            boilerplate + "add a retry to the http client",
            boilerplate + "rename the settings page title",
            boilerplate + "fix the flaky clock test",
            boilerplate + "document the cache options",
        ];

        var raw = Cos(HashedTextEmbedder.Default, corpus[0], corpus[1]);
        var fitted = Cos(HashedTextEmbedder.Default.Fit(corpus), corpus[0], corpus[1]);

        Assert.True(fitted < raw, $"{fitted} !< {raw}");
    }

    // kNN pseudo-counts

    private static readonly KnnSettings Settings = new(K: 10, MaxWeight: 3, MinSimilarity: 0.2);

    [Fact]
    public void Similar_past_runs_give_pseudo_counts_to_their_arm_only()
    {
        var index = KnnPriorIndex.Build(
        [
            Run("dsh", "fix the login bug with an empty password", true),
            Run("dsh", "login fails when the password is empty", true),
            Run("codex", "login breaks on an empty password field", false),
            Run("codex", "add a bar chart of monthly sales to the dashboard", true),
            Run("dsh", "fix the login bug with an empty password", false, kind: "question"),
        ], HashedTextEmbedder.Default);

        var counts = index.PseudoCounts("empty password breaks the login", "change", "repo", ["dsh", "codex", "agy"], Settings);

        Assert.True(counts["dsh"].S > 0);
        Assert.Equal(0, counts["dsh"].F); // the failure was a question, another kind
        Assert.True(counts["codex"].F > 0);
        Assert.Equal(0, counts["codex"].S); // the chart task is not similar enough
        Assert.Equal((0, 0), counts["agy"]);
    }

    [Fact]
    public void The_pseudo_counts_are_capped_and_take_only_k_neighbours()
    {
        var runs = Enumerable.Range(0, 30).Select(_ => Run("dsh", "fix the login bug with an empty password", true));
        var index = KnnPriorIndex.Build(runs, HashedTextEmbedder.Default);

        var capped = index.PseudoCounts("fix the login bug with an empty password", "change", "repo", ["dsh"], Settings)["dsh"];
        var loose = index.PseudoCounts("fix the login bug with an empty password", "change", "repo", ["dsh"],
            Settings with { K = 4, MaxWeight = 100 })["dsh"];
        var none = index.PseudoCounts("fix the login bug with an empty password", "change", "repo", ["dsh"],
            Settings with { MaxWeight = 0 })["dsh"];

        Assert.Equal(3, capped.S, 6);
        Assert.Equal(4, loose.S, 4); // 4 identical neighbours, similarity 1 each
        Assert.Equal((0, 0), none);
    }

    [Fact]
    public void A_model_arm_reads_its_bare_worker_and_history_is_cut_at_before()
    {
        var index = KnnPriorIndex.Build(
        [
            Run("agy", "rename the settings page title", true, at: Now.AddDays(-2)),
            Run("agy", "rename the settings page title", false, at: Now.AddDays(1)),
        ], HashedTextEmbedder.Default);

        var counts = index.PseudoCounts("rename the settings page title", "change", "repo", ["agy:gemini-4"], Settings, before: Now);

        Assert.True(counts["agy:gemini-4"].S > 0);
        Assert.Equal(0, counts["agy:gemini-4"].F);
    }

    // Bandit

    [Fact]
    public void The_prior_moves_the_posterior_and_the_propensities_but_no_more_than_its_cap()
    {
        ArmCandidate Arm(string id) => new(id, id, null, 0, 0, 0);
        (double S, double F) Stats(string arm, string scope) => (5, 5);
        var selector = new HierarchicalBanditSelector();
        IReadOnlyList<ArmCandidate> arms = [Arm("a"), Arm("b")];

        var without = selector.Select(arms, Stats, "repo", "change", new Random(3));
        var with = selector.Select(arms, Stats, "repo", "change", new Random(3),
            new Dictionary<string, (double, double)> { ["b"] = (3, 0) });

        Assert.True(Math.Abs(without.Propensities["a"] - without.Propensities["b"]) < 0.1);
        Assert.True(with.Propensities["b"] > without.Propensities["b"] + 0.1);
        var plain = HierarchicalBanditSelector.Posterior("b", Stats, "repo", "change", 6);
        var prior = HierarchicalBanditSelector.Posterior("b", Stats, "repo", "change", 6, (3, 0));
        Assert.Equal(plain.A + 3, prior.A, 9);
        Assert.Equal(plain.B, prior.B, 9);
        Assert.Equal(plain.Effective, prior.Effective); // pseudo-counts are not runs
    }

    private sealed class Source(params ArmObservation[] observations) : IArmStatsSource
    {
        public Task<IReadOnlyList<ArmObservation>> ObservationsAsync(DateTimeOffset since, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ArmObservation>>(observations);
    }

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static WorkerEntry Worker(string name) =>
        new(name, name, WorkerBilling.Subscription, Shell: false, Network: false, Models: [], Efforts: [],
            CostRank: 10, QuotaSource: null, NeedsPlan: false, Direct: false, CheapRepair: false, AnswersInPlace: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_advisor_uses_the_prior_only_when_it_is_on(bool on)
    {
        // Both arms 50% overall; a succeeds on login tasks, b on chart tasks.
        var runs = Enumerable.Range(0, 6).SelectMany(i => new[]
        {
            Run("a", $"fix the login form validation case {i}", true),
            Run("b", $"fix the login form validation case {i}", false),
            Run("a", $"draw the sales chart legend variant {i}", false),
            Run("b", $"draw the sales chart legend variant {i}", true),
        }).ToArray();
        var options = new CapatazOptions();
        options.Router.Bandit.KnnPrior = on;
        options.Router.Bandit.KnnMaxWeight = 6;

        var trace = await Build.BanditAdvisor(new Source(runs), Options.Create(options), new FixedTime())
            .SuggestAsync([Worker("a"), Worker("b")], RouteSignals.Empty, "repo", "change", 30, false, new Random(5),
                CancellationToken.None, "fix the login form validation");

        Assert.NotNull(trace);
        if (on)
        {
            Assert.Equal("bandit-v1+knn", trace.PolicyVersion);
            Assert.True(trace.Propensities["a"] > 0.75, $"{trace.Propensities["a"]}");
        }
        else
        {
            Assert.Equal("bandit-v1", trace.PolicyVersion);
            Assert.True(Math.Abs(trace.Propensities["a"] - trace.Propensities["b"]) < 0.25);
        }
    }

    // Off-policy comparison

    [Fact]
    public void Snips_prefers_the_prior_when_the_context_decides_the_best_arm()
    {
        // A uniform logging policy over two arms; a wins on login tasks, b on chart tasks, so each arm is 50% overall.
        var start = Now.AddDays(-10);
        var history = new List<ArmObservation>();
        var logged = new List<ReplayDecision>();
        for (var i = 0; i < 120; i++)
        {
            var login = i % 2 == 0;
            var arm = (i / 2) % 2 == 0 ? "a" : "b";
            var prompt = login ? $"fix the login form validation for field {i % 7}" : $"draw the sales chart legend for region {i % 5}";
            var success = login == (arm == "a");
            var at = start.AddHours(i);
            history.Add(Run(arm, prompt, success, at: at));
            logged.Add(new ReplayDecision(at, prompt, "change", "repo", ["a", "b"], arm, 0.5, success ? 1 : 0));
        }

        var bandit = new BanditOptions { KnnMaxWeight = 6, Samples = 400 };
        var report = KnnPriorEvaluation.Evaluate(history, logged, start, Now, bandit, halfLifeDays: 21, historyDays: 30,
            _ => true, HashedTextEmbedder.Default);

        Assert.Equal(120, report.Logged);
        Assert.True(report.BelowGate);
        Assert.Equal(120, report.LabelledRuns);
        Assert.NotNull(report.Without);
        Assert.NotNull(report.With);
        Assert.InRange(report.Without!.Snips, 0.35, 0.65);
        Assert.True(report.With!.Snips > report.Without.Snips + 0.15, $"{report.With.Snips} vs {report.Without.Snips}");
        Assert.True(report.With.Ess > 0 && report.Without.Ess > 0);
        Assert.Equal(120, report.Replayed);
        Assert.True(report.WithNeighbours > 100);
        Assert.True(report.BrierWith < report.BrierWithout);
        Assert.True(report.LogLossWith < report.LogLossWithout);

        // Deterministic for the same seed.
        var again = KnnPriorEvaluation.Evaluate(history, logged, start, Now, bandit, 21, 30, _ => true, HashedTextEmbedder.Default);
        Assert.Equal(report.With.Snips, again.With!.Snips);
    }

    [Fact]
    public void Without_logged_decisions_only_the_predictive_replay_is_reported()
    {
        var history = Enumerable.Range(0, 10)
            .Select(i => Run("a", $"task number {i}", i % 2 == 0, at: Now.AddHours(-i)))
            .ToList();

        var report = KnnPriorEvaluation.Evaluate(history, [], Now.AddDays(-1), Now.AddSeconds(1), new BanditOptions(), 21, 30, _ => true,
            HashedTextEmbedder.Default);

        Assert.Equal(0, report.Logged);
        Assert.Null(report.Without);
        Assert.Null(report.With);
        Assert.Equal(10, report.Replayed);
        Assert.True(report.BelowGate);
    }
}
