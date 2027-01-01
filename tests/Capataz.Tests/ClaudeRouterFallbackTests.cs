using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class ClaudeRouterFallbackTests
{
    private static readonly string[] All = ["dsh", "codex", "claude"];

    private static WorkerCatalog Catalog() => Build.WorkerCatalog(
        new WorkerRegistry(All.Select(n => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = n }))),
        Microsoft.Extensions.Options.Options.Create(new CapatazOptions()));

    private static async Task<RouteDecision> Decide(string prompt, params string[] candidates)
    {
        using var dir = new TempDir("capataz-router-rules");
        // Primary and fallback both unavailable: the rules decide.
        var router = Build.ClaudeRouter(
            new RouterOptions
            {
                Executable = "missing-claude-executable-xyz",
                Fallback = "codex",
                FallbackExecutable = "missing-codex-executable-xyz",
            },
            Catalog());
        return await router.DecideAsync(new RouteRequest(prompt, dir.Path, candidates.Length > 0 ? candidates : All, false), CancellationToken.None);
    }

    [Fact]
    public async Task A_change_request_is_not_forced_into_a_question_when_both_routers_fail()
    {
        var d = await Decide("altere X para Y em Slug.cs");

        Assert.Equal(RuleRouter.Source, d.Source);
        Assert.False(d.Question);
        Assert.Contains("missing-claude-executable-xyz", d.Reason);
    }

    [Fact]
    public async Task A_large_change_to_a_cheap_worker_keeps_its_plan_when_both_routers_fail()
    {
        var d = await Decide("Crie o vídeo de apresentação: seis cenas em Remotion, três delas em 3D, a trilha e a composição final.", "dsh");

        Assert.Equal(RuleRouter.Source, d.Source);
        Assert.Equal("dsh", d.Worker);
        Assert.Equal("plan", d.Exit);
        Assert.True(d.Plan);
    }

    [Fact]
    public async Task A_pure_question_stays_a_question_when_both_routers_fail()
    {
        var d = await Decide("Quais são os proximos passos do sistema?");

        Assert.Equal(RuleRouter.Source, d.Source);
        Assert.True(d.Question);
        Assert.Equal("answer", d.Exit);
    }
}
