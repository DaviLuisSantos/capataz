using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class PlanExecutionTests
{
    private const string NumberedAnswer = """
        Abaixo estão as melhorias mais eficazes:

        ### 1. Ativar as otimizações de build .NET
        texto

        ### 2. Configurar o `.capataz.json`
        texto

        ### 3. Verificar cada onda
        texto
        """;

    private const string PhasedAnswer = """
        # Plano: melhoria de UI/UX
        ## Fases
        ### Fase 1 — Primeira impressão
        - Splash
        ### Fase 2 — Janela nativa
        - Geometria
        ### Fase 3 — Bandeja
        - Menu
        """;

    [Theory]
    // Real follow-ups that went to one direct worker before.
    [InlineData("Pode fazer as 3", NumberedAnswer, true)]
    [InlineData("faz tudo", PhasedAnswer, true)]
    [InlineData("Ok, vai com o recomendado", PhasedAnswer, true)]
    [InlineData("manda ver", NumberedAnswer, true)]
    [InlineData("do all of them", NumberedAnswer, true)]
    // A short order with no plan behind it, or a new change after a plan, is not one.
    [InlineData("Pode fazer as 3", "Sim, dá para fazer isso.", false)]
    [InlineData("Pode fazer as 3", null, false)]
    [InlineData("faz o botão azul", PhasedAnswer, false)]
    [InlineData("Corrija o texto do botão", NumberedAnswer, false)]
    public void A_go_ahead_after_an_answer_that_lists_steps_carries_out_the_plan(string prompt, string? answer, bool expected) =>
        Assert.Equal(expected, PlanExecutionRequest.Matches(prompt, "Encontre uma forma de melhorar o CI/CD", answer));

    [Fact]
    public void The_request_that_names_the_plan_still_matches_without_an_answer() =>
        Assert.True(PlanExecutionRequest.Matches(
            "Pondere, va com o recomendado e comece a aplicação do plano. Fazendo o que der em paralelo", "Planege uma melhoria"));

    [Theory]
    [InlineData(NumberedAnswer, true)]
    [InlineData(PhasedAnswer, true)]
    [InlineData("1. um\n2. dois", false)]
    [InlineData("O projeto usa .NET 10 e 3 workers.", false)]
    [InlineData("", false)]
    public void An_answer_is_a_plan_when_it_lists_at_least_three_steps(string answer, bool expected) =>
        Assert.Equal(expected, PlanExecutionRequest.LooksLikeAPlan(answer));

    [Fact]
    public void Carrying_out_a_plan_replaces_the_smallest_plan_rule_with_waves()
    {
        var request = new LeadRequest("r", "Pode fazer as 3", ["dsh", "codex"], null, null);

        var normal = LeadPrompt.JobPart(request);
        var executing = LeadPrompt.JobPart(request with { ExecutesPlan = true });

        Assert.Contains("SMALLEST number of subtasks", normal);
        Assert.DoesNotContain(LeadPrompt.PlanExecutionHeader, normal);
        Assert.DoesNotContain("SMALLEST number of subtasks", executing);
        Assert.Contains(LeadPrompt.PlanExecutionHeader, executing);
        Assert.Contains("REPLACE the effort rules above", executing);
        Assert.Contains("Wave 0", executing);
        Assert.Contains("final integration subtask", executing);
        Assert.Contains("waves of up to 5 subtasks", executing);
    }

    [Fact]
    public void Carrying_out_a_plan_keeps_the_stable_prefix_for_the_prompt_cache()
    {
        var request = new LeadRequest("r", "Pode fazer as 3", ["dsh"], null, null, RepoMap: "src/a.cs");

        Assert.Equal(LeadPrompt.StablePrefix(request), LeadPrompt.StablePrefix(request with { ExecutesPlan = true }));
        // The cheap worker's small-step rules stay, next to the plan rules.
        Assert.Contains("SMALL, CHEAP model", LeadPrompt.JobPart(request with { ExecutesPlan = true }));
    }

    [Fact]
    public void A_plan_made_to_carry_out_a_plan_is_not_reused_for_an_ordinary_job()
    {
        string Key(bool executes) => PlanCache.Key("p", "abc", ["dsh"], "claude", "opus", executesPlan: executes);

        Assert.NotEqual(Key(false), Key(true));
        Assert.Equal(PlanCache.Key("p", "abc", ["dsh"], "claude", "opus"), Key(false));
    }
}
