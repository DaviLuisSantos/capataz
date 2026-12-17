using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>The "known project" and "no new dependency" signals of the plan-skip classifier (Lead:PlanSkipSignals).</summary>
public sealed class PlanSkipSignalsTests
{
    [Theory]
    [InlineData("npm i lodash")]
    [InlineData("run npm install left-pad and use it in the header")]
    [InlineData("yarn add zod")]
    [InlineData("dotnet add package Serilog")]
    [InlineData("dotnet add src/App.csproj package Polly")]
    [InlineData("pip install requests")]
    [InlineData("cargo add serde")]
    [InlineData("Install the axios package")]
    [InlineData("add the Humanizer library to format dates")]
    [InlineData("adicionar dependência do Dapper")]
    [InlineData("Adicione o pacote FluentValidation")]
    [InlineData("instale a biblioteca date-fns")]
    [InlineData("use a new dependency for the parser")]
    [InlineData("crie uma nova dependência para o cache")]
    public void A_request_to_add_a_package_is_a_new_dependency(string prompt) =>
        Assert.True(PlanHeuristic.AddsDependency(prompt));

    [Theory]
    [InlineData("Add a comment to README.md")]
    [InlineData("Fix the null check in Parser.cs")]
    [InlineData("adicionar validação no formulário de cadastro")]
    [InlineData("Update the dependency graph doc in docs/graph.md")]
    [InlineData("rename the package folder")]
    [InlineData("")]
    public void Other_requests_add_no_dependency(string prompt) =>
        Assert.False(PlanHeuristic.AddsDependency(prompt));

    [Theory]
    [InlineData("Add a comment to README.md", 5, 5, true, true, true)]
    [InlineData("Add a comment to README.md", 4, 5, true, false, true)]
    [InlineData("Add a comment to README.md", 1, 0, true, true, true)] // the minimum is at least one job
    [InlineData("Add a comment to README.md", 0, 0, true, false, true)]
    [InlineData("npm i lodash", 9, 5, true, true, false)]
    [InlineData("Rename Foo to Bar everywhere", 9, 5, false, true, true)]
    public void The_signals_fire_on_their_own(string prompt, int approved, int min, bool shortPrompt, bool known, bool noDependency)
    {
        var signals = PlanHeuristic.Signals(prompt, approved, min);

        Assert.Equal(new PlanSignals(shortPrompt, known, approved, noDependency), signals);
        Assert.Equal(shortPrompt && known && noDependency, signals.AllowSkip);
    }

    [Fact]
    public void The_fired_signals_are_named_in_order()
    {
        Assert.Equal([PlanSignals.ShortPromptName, PlanSignals.KnownProjectName, PlanSignals.NoNewDependencyName],
            new PlanSignals(true, true, 7, true).Fired);
        Assert.Equal([PlanSignals.NoNewDependencyName], new PlanSignals(false, false, 0, true).Fired);
    }

    private static WorkerEntry Entry(string name) => WorkerDefaults.Resolve(name, new CapatazOptions());

    private sealed class FixedRandom(double value) : Random
    {
        public override double NextDouble() => value;
    }

    [Fact]
    public void Every_signal_waives_the_cheap_worker_plan_without_a_draw()
    {
        var change = new RouteDecision(false, "dsh", null, null, false, "r", ClaudeRouter.Source);
        var options = new RouterOptions { PlanTrialRate = 0.5 };

        var waived = ClaudeRouter.WithPlanForCheapWorker(change, options, Entry("dsh"), new FixedRandom(0.9), new PlanSignals(true, true, 5, true));

        Assert.False(waived.Plan);
        Assert.Null(waived.PlanTrial);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void A_missing_signal_keeps_the_cheap_worker_plan(bool shortPrompt, bool known, bool noDependency)
    {
        var change = new RouteDecision(false, "dsh", null, null, false, "r", ClaudeRouter.Source);

        var routed = ClaudeRouter.WithPlanForCheapWorker(change, new RouterOptions(), Entry("dsh"), null,
            new PlanSignals(shortPrompt, known, 5, noDependency));

        Assert.True(routed.Plan);
    }

    private static readonly DateTimeOffset At = UsageEnv.Utc(2026, 11, 10);

    private static async Task JobAsync(UsageEnv env, string jobId, string repo, bool completed = true, bool question = false,
        string? verdict = null)
    {
        await env.Store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated(repo, "p", null, null, ["dsh"], "main", "abc", false, Question: question), new EventScope(jobId, null));
        if (completed)
            await env.JobCompletedAsync(jobId, false, env.Time.Now);
        if (verdict is not null)
            await env.Store.AppendAsync(jobId, JobEventTypes.JobReviewed, new JobReviewed(verdict), new EventScope(jobId, null));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Approved_jobs_are_counted_per_repository_and_read_again_as_new_ones_end()
    {
        using var env = await UsageEnv.CreateAsync(At);
        var options = new CapatazOptions();
        options.Lead.KnownProjectDays = 30;
        var approved = new ApprovedJobs(env.Store, Options.Create(options), env.Time);
        var repo = Path.Combine(Path.GetTempPath(), "known-repo");
        var other = Path.Combine(Path.GetTempPath(), "other-repo");

        env.Time.Now = At.AddDays(-40);
        await JobAsync(env, "too-old", repo);
        env.Time.Now = At;
        await JobAsync(env, "ok-1", repo);
        await JobAsync(env, "ok-2", repo.ToUpperInvariant() + Path.DirectorySeparatorChar);
        await JobAsync(env, "failed", repo, completed: false);
        await JobAsync(env, "question", repo, question: true);
        await JobAsync(env, "wrong", repo, verdict: ReviewVerdicts.Wrong);
        await JobAsync(env, "reviewed-again", repo, verdict: ReviewVerdicts.Wrong);
        await env.Store.AppendAsync("reviewed-again", JobEventTypes.JobReviewed, new JobReviewed(ReviewVerdicts.Correct),
            new EventScope("reviewed-again", null));
        await JobAsync(env, "elsewhere", other);

        Assert.Equal(3, await approved.CountAsync(repo, CancellationToken.None));
        Assert.Equal(1, await approved.CountAsync(other, CancellationToken.None));

        env.Time.Now = At.AddMinutes(1);
        await JobAsync(env, "ok-3", repo);
        Assert.Equal(4, await approved.CountAsync(repo, CancellationToken.None));
    }

    private static Task<AdvisorReport> ReportAsync(UsageEnv env) =>
        Build.AdvisorReportService(env.Store, Options.Create(new CapatazOptions()))
            .GetAsync(UsageEnv.Utc(2026, 11, 1, 0), UsageEnv.Utc(2026, 12, 1, 0), CancellationToken.None);

    private static async Task TrialJobAsync(UsageEnv env, string jobId, string arm, PlanSignals? signals, bool completed)
    {
        env.Time.Now = At;
        var decision = new RouteDecision(false, "dsh", null, null, arm == PlanTrial.Lead, "r", "haiku",
            PlanTrial: new PlanTrial(arm, 0.5), PlanSignals: signals);
        await env.Store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated("repo", "prompt", null, null, ["dsh"], "main", "abc", false, SkipPlan: arm != PlanTrial.Lead,
                Decision: decision),
            new EventScope(jobId, null));
        env.Time.Now = At.AddSeconds(10);
        if (completed)
            await env.JobCompletedAsync(jobId, false, env.Time.Now);
        else
            await env.Store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed("x", []), new EventScope(jobId, null));
    }

    [Fact]
    public async Task The_lead_trial_is_also_split_by_the_signals_that_fired()
    {
        using var env = await UsageEnv.CreateAsync(At);
        var all = new PlanSignals(true, true, 6, true);
        var unknown = new PlanSignals(true, false, 1, true);
        await TrialJobAsync(env, "d1", PlanTrial.Direct, all, true);
        await TrialJobAsync(env, "d2", PlanTrial.Direct, all, true);
        await TrialJobAsync(env, "d3", PlanTrial.Direct, unknown, false);
        await TrialJobAsync(env, "l1", PlanTrial.Lead, unknown, true);
        // An older decision without signals counts only in the plain arms.
        await TrialJobAsync(env, "old", PlanTrial.Lead, null, true);

        var report = await ReportAsync(env);

        Assert.Equal([(PlanTrial.Direct, 3), (PlanTrial.Lead, 2)], report.PlanTrial!.Select(a => (a.Arm, a.N)));
        var split = report.PlanTrialBySignals!;
        Assert.Equal(["direct+signals", "direct-signals", "lead-signals"], split.Select(a => a.Arm));
        Assert.Equal([(2, 1.0), (1, 0.0), (1, 1.0)], split.Select(a => (a.N, a.Rate)));
    }
}
