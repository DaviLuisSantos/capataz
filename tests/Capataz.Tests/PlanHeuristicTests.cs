using Capataz.Core.Jobs;

namespace Capataz.Tests;

public sealed class PlanHeuristicTests
{
    [Theory]
    [InlineData("Corrija o typo no README.md")]
    [InlineData("Fix the null check in Foo.cs")]
    [InlineData("Add a --verbose flag to Program.cs and Options.cs")]
    [InlineData("Adicione um botao de copiar na tela de pedidos")]
    public void Small_single_action_prompts_skip_the_plan(string prompt)
    {
        Assert.True(PlanHeuristic.ShouldSkipPlan(prompt, out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Theory]
    [InlineData("Renomeie a classe Foo para Bar")]
    [InlineData("Rename Foo to Bar")]
    [InlineData("Refatore o modulo de pagamentos")]
    [InlineData("Refactor the payment module")]
    [InlineData("Migrar o banco para Postgres")]
    [InlineData("Migrate the db to Postgres")]
    [InlineData("Atualize todo o projeto para net10")]
    [InlineData("Update the whole project to net10")]
    [InlineData("Format all files")]
    [InlineData("Revise a arquitetura do servidor")]
    [InlineData("Review the architecture")]
    [InlineData("Crie o endpoint e depois teste")]
    [InlineData("Create the endpoint and then test it")]
    [InlineData("Corrija o bug e também atualize a doc")]
    [InlineData("Fix the bug, also update the docs")]
    public void Broad_words_force_a_plan(string prompt)
    {
        Assert.False(PlanHeuristic.ShouldSkipPlan(prompt, out var reason));
        Assert.Contains("broad", reason);
    }

    [Fact]
    public void Long_prompt_forces_a_plan()
    {
        Assert.False(PlanHeuristic.ShouldSkipPlan(new string('a', 301), out _));
        Assert.True(PlanHeuristic.ShouldSkipPlan(new string('a', 300), out _));
    }

    [Fact]
    public void Multiline_or_list_prompt_forces_a_plan()
    {
        Assert.False(PlanHeuristic.ShouldSkipPlan("Fix this\nand that", out _));
        Assert.False(PlanHeuristic.ShouldSkipPlan("- fix this", out _));
        Assert.False(PlanHeuristic.ShouldSkipPlan("1. fix this", out _));
    }

    [Fact]
    public void Several_sentences_force_a_plan()
    {
        Assert.False(PlanHeuristic.ShouldSkipPlan("Fix the bug. Then update the docs.", out _));
    }

    [Fact]
    public void More_than_two_files_force_a_plan()
    {
        Assert.False(PlanHeuristic.ShouldSkipPlan("Edit A.cs, B.cs and C.cs", out var reason));
        Assert.Contains("files", reason);
    }

    [Fact]
    public void Empty_prompt_does_not_skip()
    {
        Assert.False(PlanHeuristic.ShouldSkipPlan("  ", out _));
    }
}
