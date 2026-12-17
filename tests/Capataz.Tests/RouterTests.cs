using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class RouterTests
{
    private static readonly string[] All = ["dsh", "codex", "claude"];

    private static WorkerEntry Entry(string name) => WorkerDefaults.Resolve(name, new CapatazOptions());

    private static WorkerEntry[] Entries(IEnumerable<string> names) => [.. names.Select(Entry)];

    /// <summary>The catalog with fake "dsh", "codex" and "claude" workers.</summary>
    private static WorkerCatalog Catalog(IRouteSignals? signals = null, IBudgetGuard? budget = null) => new(
        new WorkerRegistry(All.Select(n => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = n }))),
        Microsoft.Extensions.Options.Options.Create(new CapatazOptions()), signals, budget);

    private static string Prompt(RouteRequest request, RouteSignals? signals = null, double warnAtPercent = 75) =>
        ClaudeRouter.BuildPrompt(request, Entries(request.Candidates), signals, warnAtPercent);

    private static string Envelope(string body) =>
        "{\"type\":\"result\",\"is_error\":false,\"duration_ms\":900,\"total_cost_usd\":0.002," +
        "\"usage\":{\"input_tokens\":10,\"output_tokens\":5},\"modelUsage\":{\"claude-haiku-test\":{}}," + body + "}";

    private static string Answer(bool question = false, string worker = "dsh", string? model = null, string? effort = null,
        bool plan = false, bool confident = true) =>
        JsonSerializer.Serialize(new { question, worker, model, effort, plan, confident, reason = "because" });

    private static string Structured(string answer) => Envelope("\"structured_output\":" + answer);

    private static async Task<string> WriteFake(TempDir dir, string output, bool hang = false)
    {
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "out.json"), output);
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-claude.cmd");
            var wait = hang ? "ping -n 30 127.0.0.1 > nul\r\n" : "";
            await File.WriteAllTextAsync(exe,
                "@echo off\r\necho %*> \"%~dp0args.txt\"\r\nmore > \"%~dp0stdin.txt\"\r\n" + wait + "type \"%~dp0out.json\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-claude.sh");
            var wait = hang ? "sleep 30\n" : "";
            await File.WriteAllTextAsync(exe,
                "#!/bin/sh\nd=$(dirname \"$0\")\necho \"$@\" > \"$d/args.txt\"\ncat > \"$d/stdin.txt\"\n" + wait + "cat \"$d/out.json\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return exe;
    }

    private static RouteRequest Request(string repo, bool force = false, string? previous = null, IReadOnlyList<string>? candidates = null) =>
        new("fix the bug in Slug.cs", repo, candidates ?? All, force, previous);

    private static ClaudeRouter Router(string exe, IBudgetGuard? budget = null, int timeoutSeconds = 30) =>
        new(new RouterOptions { Executable = exe, TimeoutSeconds = timeoutSeconds }, Catalog(budget: budget), budget);

    private static void AssertRules(RouteDecision d)
    {
        Assert.Equal("rules", d.Source);
        // The request alters code: the rules no longer force a question.
        Assert.False(d.Question);
        Assert.False(d.Plan);
        Assert.Equal("codex", d.Worker);
        Assert.Null(d.Model);
        Assert.Null(d.Effort);
    }

    [Fact]
    public async Task Calls_the_cli_without_tools_and_returns_the_decision_with_usage()
    {
        using var dir = new TempDir("capataz-router");
        var exe = await WriteFake(dir, Structured(Answer(worker: "codex", effort: "high", plan: true)));

        var d = await Router(exe).DecideAsync(Request(dir.Path, previous: "list the pending items"), CancellationToken.None);

        Assert.Equal("haiku", d.Source);
        Assert.False(d.Question);
        Assert.Equal("codex", d.Worker);
        Assert.Equal("high", d.Effort);
        Assert.True(d.Plan);
        Assert.Equal("because", d.Reason);
        Assert.Equal(0.002m, d.Usage!.CostUsd);
        Assert.Equal("claude-haiku-test", d.Usage.Model);
        Assert.Equal("claude", d.Usage.Provider);

        var args = File.ReadAllText(Path.Combine(dir.Path, "args.txt"));
        Assert.Contains("-p --output-format json --model haiku --json-schema", args);
        Assert.Contains(OperatingSystem.IsWindows() ? "--tools \"\" --safe-mode" : "--tools  --safe-mode", args);
        Assert.Contains("--no-session-persistence", args);

        var stdin = File.ReadAllText(Path.Combine(dir.Path, "stdin.txt"));
        Assert.Contains("fix the bug in Slug.cs", stdin);
        Assert.Contains("list the pending items", stdin);
    }

    [Theory]
    [InlineData("claude", "opus", "high", "opus", "high")]
    [InlineData("claude", "haiku", "max", "haiku", "max")]
    [InlineData("codex", "opus", "medium", null, "medium")]
    [InlineData("dsh", "sonnet", "low", null, null)]
    public void Model_and_effort_depend_on_the_worker(string worker, string model, string effort, string? expectedModel, string? expectedEffort)
    {
        var d = ClaudeRouter.Parse(
            Structured(Answer(worker: worker, model: model, effort: effort)), 0, Entries(All), out _)!;

        Assert.Equal(worker, d.Worker);
        Assert.Equal(expectedModel, d.Model);
        Assert.Equal(expectedEffort, d.Effort);
    }

    [Theory]
    [InlineData(false, "dsh", true, false, true)] // not confident: question, no plan
    [InlineData(true, "codex", true, true, true)] // a question never plans
    [InlineData(false, "claude", true, true, false)] // claude runs directly
    public void Plan_and_question_are_sanitized(bool question, string worker, bool plan, bool confident, bool expectedQuestion)
    {
        var d = ClaudeRouter.Parse(
            Structured(Answer(question, worker, plan: plan, confident: confident)), 0, Entries(All), out _)!;

        Assert.Equal(expectedQuestion, d.Question);
        Assert.False(d.Plan);
    }

    [Fact]
    public void Reads_a_fenced_result_string()
    {
        var fenced = "```json\n" + Answer(worker: "DSH") + "\n```";

        var d = ClaudeRouter.Parse(Envelope("\"result\":" + JsonSerializer.Serialize(fenced)), 0, Entries(All), out _)!;

        Assert.Equal("dsh", d.Worker);
        Assert.False(d.Question);
    }

    [Theory]
    [InlineData("not json", 0)]
    [InlineData("", 1)]
    [InlineData("{\"is_error\":true,\"result\":\"rate limited\"}", 0)]
    [InlineData("{\"structured_output\":{\"question\":false,\"worker\":\"dsh\"}}", 1)]
    [InlineData("{\"structured_output\":{\"question\":false,\"worker\":\"other\",\"confident\":true}}", 0)]
    [InlineData("{\"structured_output\":{\"worker\":\"dsh\"}}", 0)]
    [InlineData("{\"result\":\"I think it is a question\"}", 0)]
    [InlineData("{\"type\":\"result\"}", 0)]
    public void Unusable_answers_give_no_decision(string output, int exitCode)
    {
        Assert.Null(ClaudeRouter.Parse(output, exitCode, Entries(All), out var error));
        Assert.NotEmpty(error);
    }

    [Fact]
    public async Task Unreadable_answer_falls_back_to_rules_and_keeps_the_usage()
    {
        using var dir = new TempDir("capataz-router");
        var exe = await WriteFake(dir, Envelope("\"result\":\"no idea\""));

        var d = await Router(exe).DecideAsync(Request(dir.Path), CancellationToken.None);

        AssertRules(d);
        Assert.Equal(0.002m, d.Usage!.CostUsd);
    }

    [Fact]
    public async Task Timeout_falls_back_to_rules_and_counts_the_call()
    {
        using var dir = new TempDir("capataz-router");
        var exe = await WriteFake(dir, Structured(Answer()), hang: true);

        var d = await Router(exe, timeoutSeconds: 1).DecideAsync(Request(dir.Path), CancellationToken.None);

        AssertRules(d);
        Assert.Contains("timed out", d.Reason);
        Assert.NotNull(d.Usage);
    }

    [Fact]
    public async Task Missing_executable_falls_back_to_rules_without_usage()
    {
        using var dir = new TempDir("capataz-router");

        var d = await Router(Path.Combine(dir.Path, "missing.exe")).DecideAsync(Request(dir.Path), CancellationToken.None);

        AssertRules(d);
        Assert.Null(d.Usage);
    }

    [Fact]
    public async Task Refused_budget_falls_back_to_rules_without_calling_the_cli()
    {
        using var dir = new TempDir("capataz-router");
        var exe = await WriteFake(dir, Structured(Answer()));

        var d = await Router(exe, new FakeBudget(used: 2, limit: 2)).DecideAsync(Request(dir.Path), CancellationToken.None);

        AssertRules(d);
        Assert.Null(d.Usage);
        Assert.False(File.Exists(Path.Combine(dir.Path, "args.txt")));
    }

    [Theory]
    [InlineData(0, false, "claude", "opus")]
    [InlineData(1, false, "codex", null)] // the routing call takes the last one
    [InlineData(1, true, "claude", "opus")]
    public async Task Claude_becomes_codex_when_no_call_is_left_for_it(int used, bool force, string worker, string? model)
    {
        using var dir = new TempDir("capataz-router");
        var exe = await WriteFake(dir, Structured(Answer(worker: "claude", model: "opus", effort: "high")));

        var d = await Router(exe, new FakeBudget(used, limit: 2)).DecideAsync(Request(dir.Path, force), CancellationToken.None);

        Assert.Equal("haiku", d.Source);
        Assert.Equal(worker, d.Worker);
        Assert.Equal(model, d.Model);
        Assert.Equal("high", d.Effort);
        Assert.False(d.Plan);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_swallowed()
    {
        using var dir = new TempDir("capataz-router");
        var exe = await WriteFake(dir, Structured(Answer()));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Router(exe).DecideAsync(Request(dir.Path), cts.Token));
    }

    [Theory]
    [InlineData("claude,codex,dsh", "codex")] // dsh needs a plan, which costs it the lead
    [InlineData("claude,codex", "codex")]
    [InlineData("claude", "claude")]
    public async Task Rules_ask_a_question_with_the_cheapest_candidate(string candidates, string expected)
    {
        var request = Request("repo", candidates: candidates.Split(',')) with { Prompt = "what does Slug.cs do?" };

        var d = await new RuleRouter(Catalog()).DecideAsync(request, CancellationToken.None);

        Assert.True(d.Question);
        Assert.False(d.Plan);
        Assert.Equal(expected, d.Worker);
        Assert.Equal("rules", d.Source);
    }

    private static ClaudeRouter Router(string exe, IRouteSignals signals) =>
        new(new RouterOptions { Executable = exe, TimeoutSeconds = 30 }, Catalog(signals), signals: signals);

    private static FakeSignals Quotas(params (string Worker, double Used)[] quotas) =>
        new(new RouteSignals([.. quotas.Select(q => new QuotaSignal(q.Worker, q.Used, "30 dias", null))], []));

    [Theory]
    [InlineData(89.9, true, true)]
    [InlineData(90, true, false)]
    [InlineData(100, false, true)] // the request fixed the workers
    public async Task A_worker_without_quota_is_not_a_candidate(double used, bool auto, bool kept)
    {
        using var dir = new TempDir("capataz-router");
        var exe = await WriteFake(dir, Structured(Answer(worker: "codex")));

        var d = await Router(exe, Quotas(("codex", used)))
            .DecideAsync(Request(dir.Path) with { AutoWorkers = auto }, CancellationToken.None);

        Assert.Equal(kept ? "haiku" : "rules", d.Source);
        Assert.Equal(kept ? "codex" : "dsh", d.Worker);
        var stdin = File.ReadAllText(Path.Combine(dir.Path, "stdin.txt"));
        Assert.Equal(kept, stdin.Contains("- codex: flat subscription"));
        var args = File.ReadAllText(Path.Combine(dir.Path, "args.txt"));
        Assert.Equal(kept, args.Contains("codex"));
    }

    [Fact]
    public async Task The_fallback_skips_a_worker_without_quota()
    {
        using var dir = new TempDir("capataz-router");

        var d = await Router(Path.Combine(dir.Path, "missing.exe"), Quotas(("codex", 95)))
            .DecideAsync(Request(dir.Path, candidates: ["codex", "claude"]), CancellationToken.None);

        Assert.Equal("claude", d.Worker);
    }

    [Fact]
    public async Task No_candidate_is_removed_when_none_would_be_left()
    {
        using var dir = new TempDir("capataz-router");
        var exe = await WriteFake(dir, Structured(Answer(worker: "codex")));
        // Over the pace, with quota left: such workers come back when nobody else is left.
        var signals = new FakeSignals(new RouteSignals(
            [new("codex", 80, "week", null, 95), new("claude", 85, "week", null, 92)], []));

        var d = await Router(exe, signals)
            .DecideAsync(Request(dir.Path, candidates: ["codex", "claude"]), CancellationToken.None);

        Assert.Equal("haiku", d.Source);
        Assert.Equal("codex", d.Worker);
    }

    [Fact]
    public async Task A_spent_quota_never_comes_back_and_the_model_is_not_asked()
    {
        using var dir = new TempDir("capataz-router");
        var exe = await WriteFake(dir, Structured(Answer(worker: "codex")));

        var d = await Router(exe, Quotas(("codex", 99), ("claude", 92)))
            .DecideAsync(Request(dir.Path, candidates: ["codex", "claude"]), CancellationToken.None);

        Assert.Equal("rules", d.Source);
        Assert.False(File.Exists(Path.Combine(dir.Path, "stdin.txt")));
    }

    [Fact]
    public void Prompt_shows_quotas_and_history()
    {
        var reset = new DateTimeOffset(2026, 12, 1, 14, 30, 0, TimeSpan.Zero);
        var signals = new RouteSignals(
            [new("codex", 77.5, "30 dias", reset), new("claude", 20, "week", null)],
            [new("dsh", false, true, 4, 3, 42_000, 0.301, 0.954), new("codex", true, false, 10, 9, 185_000, 0.596, 0.982)]);

        var prompt = Prompt(Request("repo"), signals, warnAtPercent: 75);

        Assert.Contains("- codex: 77.5% used (window: 30 dias, resets 2026-12-01 14:30 +00:00)", prompt);
        Assert.Contains("codex is close to its limit: prefer another worker.", prompt);
        Assert.Contains("- claude: 20% used (window: week)", prompt);
        Assert.DoesNotContain("claude is close", prompt);
        Assert.Contains("- dsh, changes, this repository: 3/4 ok (Wilson 30–95%), median 42s", prompt);
        Assert.Contains("- codex, questions, all repositories: 9/10 ok (Wilson 60–98%), median 3m 5s", prompt);
        Assert.Contains("cite the quota or history signal", prompt);
    }

    [Fact]
    public void Prompt_shows_only_candidates_and_warns_only_automatic_choices()
    {
        var signals = new RouteSignals([new("codex", 80, "30 dias", null)], [new("claude", false, true, 3, 3, 1000)]);

        var pinned = Prompt(Request("repo") with { AutoWorkers = false }, signals);
        var other = Prompt(Request("repo", candidates: ["dsh"]), signals);

        Assert.Contains("- codex: 80% used", pinned);
        Assert.DoesNotContain("prefer another worker", pinned);
        Assert.Equal(Prompt(Request("repo", candidates: ["dsh"])), other);
    }

    [Fact]
    public void Prompt_shows_the_conversation_only_when_there_is_one()
    {
        var with = Prompt(Request("repo") with { Conversation = "1. add a README\n2. fix the logger" });
        var without = Prompt(Request("repo"));

        Assert.Contains("<conversation>", with);
        Assert.Contains("2. fix the logger", with);
        Assert.True(with.IndexOf("</conversation>", StringComparison.Ordinal) < with.IndexOf("<request>", StringComparison.Ordinal));
        Assert.DoesNotContain("<conversation>", without);
        Assert.Equal(without, Prompt(Request("repo") with { Conversation = "  " }));
    }

    [Fact]
    public void Prompt_keeps_only_the_end_of_a_long_conversation()
    {
        var kept = "KEPT-START" + new string('x', 12000 - "KEPT-START".Length - "THE-END".Length) + "THE-END";

        var prompt = Prompt(Request("repo") with { Conversation = "DROPPED" + kept });

        Assert.Contains("..." + kept, prompt);
        Assert.DoesNotContain("DROPPED", prompt);
    }

    [Fact]
    public void Prompt_keeps_a_single_issue_with_one_main_change_out_of_a_plan()
    {
        var prompt = Prompt(Request("repo"));

        Assert.Contains("A single issue or request with ONE main change is small even when the text is long", prompt);
        Assert.Contains("set plan=false.", prompt);
    }

    [Theory]
    [InlineData("dsh", false, false, true, true)]    // change to the cheap worker: always planned
    [InlineData("dsh", true, false, true, false)]    // a question is never planned
    [InlineData("codex", false, false, true, false)] // stronger worker: the router's choice stands
    [InlineData("dsh", false, false, false, false)]  // rule switched off
    [InlineData("codex", false, true, true, true)]   // a router plan is kept
    public void Changes_for_a_cheap_worker_always_get_a_plan(string worker, bool question, bool routerPlan, bool ruleOn, bool expected)
    {
        var decision = new RouteDecision(question, worker, null, null, routerPlan, "r", ClaudeRouter.Source);
        var options = new RouterOptions { PlanForCheapWorkers = ruleOn };

        Assert.Equal(expected, ClaudeRouter.WithPlanForCheapWorker(decision, options, Entry(worker)).Plan);
    }

    private sealed class FixedRandom(double value) : Random
    {
        public override double NextDouble() => value;
    }

    [Theory]
    [InlineData(0.2, false, "direct", 0.5)]
    [InlineData(0.8, true, "lead", 0.5)]
    public void The_lead_trial_draws_and_records_the_arm(double draw, bool plan, string arm, double propensity)
    {
        var decision = new RouteDecision(false, "dsh", null, null, false, "r", ClaudeRouter.Source, Complexity: Complexities.Simple);
        var options = new RouterOptions { PlanTrialRate = 0.5 };

        var routed = ClaudeRouter.WithPlanForCheapWorker(decision, options, Entry("dsh"), new FixedRandom(draw));

        Assert.Equal(plan, routed.Plan);
        Assert.Equal(new PlanTrial(arm, propensity), routed.PlanTrial);
    }

    [Theory]
    [InlineData(Complexities.Moderate)]
    [InlineData(Complexities.Complex)]
    [InlineData(null)]
    public void The_lead_trial_never_draws_for_work_that_is_not_known_to_be_simple(string? complexity)
    {
        var decision = new RouteDecision(false, "dsh", null, null, false, "r", ClaudeRouter.Source, Complexity: complexity);
        var options = new RouterOptions { PlanTrialRate = 1 };

        var routed = ClaudeRouter.WithPlanForCheapWorker(decision, options, Entry("dsh"), new FixedRandom(0));

        Assert.True(routed is { Plan: true, PlanTrial: null });
    }

    [Fact]
    public void The_lead_trial_leaves_other_decisions_alone()
    {
        var options = new RouterOptions { PlanTrialRate = 0.5 };
        var rng = new FixedRandom(0.1);
        var change = new RouteDecision(false, "dsh", null, null, false, "r", ClaudeRouter.Source);

        // No draw without a generator, with the trial off, for a stronger worker or for a plan the router asked for.
        Assert.True(ClaudeRouter.WithPlanForCheapWorker(change, options, Entry("dsh")) is { Plan: true, PlanTrial: null });
        Assert.True(ClaudeRouter.WithPlanForCheapWorker(change, new RouterOptions { PlanTrialRate = 0 }, Entry("dsh"), rng) is { Plan: true, PlanTrial: null });
        Assert.True(ClaudeRouter.WithPlanForCheapWorker(change with { Worker = "codex" }, options, Entry("codex"), rng) is { Plan: false, PlanTrial: null });
        Assert.True(ClaudeRouter.WithPlanForCheapWorker(change with { Plan = true }, options, Entry("dsh"), rng) is { Plan: true, PlanTrial: null });
    }

    [Fact]
    public void A_worker_that_needs_a_plan_gets_one_without_being_listed()
    {
        var decision = new RouteDecision(false, "extra", null, null, false, "r", ClaudeRouter.Source);
        var entry = Entry("extra") with { NeedsPlan = true };

        Assert.True(ClaudeRouter.WithPlanForCheapWorker(decision, new RouterOptions(), entry).Plan);
    }

    [Fact]
    public void Prompt_asks_for_a_plan_when_a_list_of_independent_items_must_be_carried_out()
    {
        var prompt = Prompt(Request("repo"));

        Assert.Contains("carry out a list with several", prompt);
        Assert.Contains("independent items, including a list given earlier in the conversation, set plan=true.", prompt);
    }

    [Fact]
    public async Task Failing_signals_do_not_discard_the_decision()
    {
        using var dir = new TempDir("capataz-router");
        var exe = await WriteFake(dir, Structured(Answer(worker: "codex")));

        var d = await Router(exe, new FakeSignals(null)).DecideAsync(Request(dir.Path), CancellationToken.None);

        Assert.Equal("haiku", d.Source);
        Assert.Equal("codex", d.Worker);
        Assert.DoesNotContain("quota", File.ReadAllText(Path.Combine(dir.Path, "stdin.txt")));
    }

    [RealFact]
    public async Task Real_router_separates_questions_from_changes()
    {
        using var dir = new TempDir("capataz-router");
        var options = new RouterOptions();
        if (Environment.GetEnvironmentVariable("CAPATAZ_CLAUDE") is { Length: > 0 } exe)
            options.Executable = exe;
        var router = new ClaudeRouter(options, Catalog());
        (string Prompt, bool Question)[] cases =
        [
            ("Verifique as pendencias do sistema", true),
            ("Quais são os proximos passos do sistema?", true),
            ("corrija o bug em Slug.cs", false),
        ];

        foreach (var (prompt, question) in cases)
        {
            var d = await router.DecideAsync(new RouteRequest(prompt, dir.Path, All, false), CancellationToken.None);

            Assert.True(d.Source == "haiku", $"'{prompt}' fell back to rules: {d.Reason}");
            Assert.True(d.Question == question, $"'{prompt}' was routed with question={d.Question}: {d.Reason}");
        }
    }

    [RealFact]
    public async Task Real_router_plans_a_list_accepted_from_the_conversation()
    {
        using var dir = new TempDir("capataz-router");
        var options = new RouterOptions();
        if (Environment.GetEnvironmentVariable("CAPATAZ_CLAUDE") is { Length: > 0 } exe)
            options.Executable = exe;
        const string conversation =
            "Request: What is pending in the system?\n" +
            "Answer: There are 3 independent pending items:\n" +
            "1. Add CSV export to the reports screen.\n" +
            "2. Fix the date validation in the customer form.\n" +
            "3. Write the installation section of the README.\n" +
            "Do you want me to carry them out?";
        // Without claude, which never plans.
        var request = new RouteRequest("Pode executar", dir.Path, ["dsh", "codex"], false, Conversation: conversation);

        var d = await new ClaudeRouter(options, Catalog()).DecideAsync(request, CancellationToken.None);

        Assert.True(d.Source == "haiku", $"fell back to rules: {d.Reason}");
        Assert.False(d.Question, $"routed as a question: {d.Reason}");
        Assert.True(d.Plan, $"routed without a plan: {d.Reason}");
    }

    [Fact]
    public async Task Prompt_includes_previous_worker_affinity_and_falls_back_to_dsh_when_claude_unavailable()
    {
        using var dir = new TempDir("capataz-router-fb");
        var dshLine = "{\"type\":\"text\",\"text\":" + JsonSerializer.Serialize(Answer(worker: "codex", plan: false)) + "}";
        var fbExe = await WriteFake(dir, dshLine + "\n");

        var router = new ClaudeRouter(
            new RouterOptions
            {
                Executable = "missing-claude-executable-xyz",
                Fallback = "dsh",
                FallbackExecutable = fbExe,
            },
            Catalog());

        var req = new RouteRequest("fix bug in Foo.cs", dir.Path, All, false, PreviousWorker: "codex");
        var d = await router.DecideAsync(req, CancellationToken.None);

        Assert.Equal("dsh", d.Source);
        Assert.Equal("codex", d.Worker);
        var stdin = File.ReadAllText(Path.Combine(dir.Path, "stdin.txt"));
        Assert.Contains("previously handled by 'codex'", stdin);
    }

    [Fact]
    public async Task Dsh_fallback_costs_the_call_with_the_configured_price_only()
    {
        using var dir = new TempDir("capataz-router-fbp");
        var step = "{\"type\":\"status\",\"phase\":\"step_end\",\"usage\":{\"inputTokens\":500000,\"cacheReadTokens\":0,\"outputTokens\":0}}";
        var text = "{\"type\":\"text\",\"text\":" + JsonSerializer.Serialize(Answer(worker: "codex", plan: false)) + "}";
        var fbExe = await WriteFake(dir, step + "\n" + text + "\n");
        var options = new RouterOptions { Executable = "missing-claude-executable-xyz", Fallback = "dsh", FallbackExecutable = fbExe };
        var price = new ModelPrice { InputPerMillion = 2m, CachedInputPerMillion = 0m, OutputPerMillion = 0m, PeakMultiplier = 1m };

        var priced = await new ClaudeRouter(options, Catalog(), dshPrice: price).DecideAsync(Request(dir.Path), CancellationToken.None);
        var unpriced = await new ClaudeRouter(options, Catalog()).DecideAsync(Request(dir.Path), CancellationToken.None);

        Assert.Equal(("dsh", 1.0m), (priced.Source, priced.Usage!.CostUsd));
        // Without a price the cost is not estimated: no made-up default.
        Assert.Equal(("dsh", 0m), (unpriced.Source, unpriced.Usage!.CostUsd));
    }

    [Theory]
    [InlineData("antigravity")]
    [InlineData("agy-fast")]
    public async Task Antigravity_is_no_router_fallback_and_the_rules_decide_with_a_reason(string name)
    {
        using var dir = new TempDir("capataz-router-agy");
        var fbExe = await WriteFake(dir, "{}\n");
        var router = new ClaudeRouter(
            new RouterOptions { Executable = "missing-claude-executable-xyz", Fallback = name, FallbackExecutable = fbExe }, Catalog());

        var d = await router.DecideAsync(Request(dir.Path), CancellationToken.None);

        Assert.Equal(RuleRouter.Source, d.Source);
        Assert.Contains($"fallback '{name}' is not supported", d.Reason);
        Assert.False(File.Exists(Path.Combine(dir.Path, "args.txt")));
    }

    /// <summary>Fixed signals; null makes reading them fail.</summary>
    private sealed class FakeSignals(RouteSignals? value) : IRouteSignals
    {
        public Task<RouteSignals> GetAsync(string repoPath, CancellationToken ct) =>
            value is null ? throw new IOException("signals unavailable") : Task.FromResult(value);
    }

    /// <summary>Daily Claude call limit with a fixed number of calls already used.</summary>
    private sealed class FakeBudget(int used, int limit) : IBudgetGuard
    {
        public Task<BudgetDecision> CheckWorkerAsync(string worker, IReadOnlyList<string> allowedWorkers, string? jobId, string? subtaskId, bool force, CancellationToken ct) =>
            Task.FromResult(new BudgetDecision(BudgetAction.Allow, worker, null));

        public Task<BudgetDecision> CheckClaudeCallAsync(string? jobId, bool force, CancellationToken ct) =>
            Task.FromResult(new BudgetDecision(force || used < limit ? BudgetAction.Allow : BudgetAction.Refuse, "claude", null));

        public Task<BudgetStatus> GetStatusAsync(DateTimeOffset? now, CancellationToken ct) =>
            Task.FromResult(new BudgetStatus("2026-11", 0, null, 0, used, limit, used, null, false, used >= limit));
    }

    [Fact]
    public async Task With_a_rule_worker_the_model_only_classifies_and_the_worker_stays()
    {
        using var dir = new TempDir("capataz-router");
        var exe = await WriteFake(dir, Structured(Answer(worker: "codex", plan: true)));

        var d = await Router(exe).DecideAsync(Request(dir.Path) with { RuleWorker = "dsh" }, CancellationToken.None);

        // The model answered a worker it was not offered: the rule worker stays all the same.
        Assert.Equal("dsh", d.Worker);
        var stdin = File.ReadAllText(Path.Combine(dir.Path, "stdin.txt"));
        Assert.Contains("worker: always \"dsh\"", stdin);
        Assert.DoesNotContain("- codex:", stdin);
        Assert.DoesNotContain("- claude:", stdin);
    }

    [Fact]
    public async Task With_a_rule_worker_the_classification_comes_from_the_model()
    {
        using var dir = new TempDir("capataz-router");
        var exe = await WriteFake(dir, Structured(Answer(worker: "codex", effort: "high", plan: true)));

        var d = await Router(exe).DecideAsync(Request(dir.Path) with { RuleWorker = "codex" }, CancellationToken.None);

        Assert.Equal("haiku", d.Source);
        Assert.Equal("codex", d.Worker);
        Assert.Equal("high", d.Effort);
        Assert.True(d.Plan);
        Assert.False(d.Question);
    }

    [Fact]
    public async Task A_rule_worker_that_cannot_run_leaves_the_choice_to_the_model()
    {
        using var dir = new TempDir("capataz-router");
        var exe = await WriteFake(dir, Structured(Answer(worker: "codex")));

        var d = await Router(exe).DecideAsync(Request(dir.Path) with { RuleWorker = "ghost" }, CancellationToken.None);

        Assert.Equal("codex", d.Worker);
        var stdin = File.ReadAllText(Path.Combine(dir.Path, "stdin.txt"));
        Assert.Contains("- dsh:", stdin);
        Assert.Contains("- codex:", stdin);
    }

    [Fact]
    public async Task With_a_rule_worker_the_policy_still_weighs_every_eligible_worker()
    {
        using var dir = new TempDir("capataz-router");
        var exe = await WriteFake(dir, Structured(Answer(worker: "dsh")));
        var policy = new RecordingPolicy();
        var router = new ClaudeRouter(new RouterOptions { Executable = exe, TimeoutSeconds = 30 }, Catalog(), policy: policy);

        var d = await router.DecideAsync(Request(dir.Path) with { RuleWorker = "dsh" }, CancellationToken.None);

        // The router model is offered the rule worker alone; the selector sees all of them, so active mode can move it.
        Assert.Equal("dsh", d.Worker);
        var stdin = File.ReadAllText(Path.Combine(dir.Path, "stdin.txt"));
        Assert.DoesNotContain("- codex:", stdin);
        Assert.Contains("dsh", policy.Last!.AllowedWorkers);
        Assert.Contains("codex", policy.Last!.AllowedWorkers);
    }

    private sealed class RecordingPolicy : IModelPolicy
    {
        public PolicyRequest? Last { get; private set; }

        public Task<PolicyChoice> ChooseAsync(PolicyRequest request, CancellationToken ct)
        {
            Last = request;
            return Task.FromResult(new PolicyChoice(true,
                new Capataz.Core.Events.RouteResolution("route", request.PlannedWorker, request.PlannedModel, request.PlannedEffort,
                    request.PlannedWorker, request.PlannedModel, request.PlannedEffort, request.PlannedReason)));
        }
    }
}
