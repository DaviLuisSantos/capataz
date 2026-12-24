using Capataz.Core.Contracts;
using Capataz.Core.Jobs;
using Xunit;

namespace Capataz.Tests;

public class PlanWorkDiamondTests
{
    private static Subtask S(string id, params string[] dependsOn) =>
        new(id, $"Title {id}", $"Do {id}", [$"{id}.txt"], dependsOn, "done", "fake");

    private static Plan Diamond() => new([S("A"), S("B", "A"), S("C", "A"), S("D", "B", "C")]);

    [Fact]
    public void With_equal_branch_costs_work_is_the_sum_and_chain_is_the_longest_path()
    {
        var (work, chain) = PlanWork.Of(Diamond(), _ => 1.0);

        Assert.Equal(4.0, work);
        Assert.Equal(3.0, chain);
    }

    [Fact]
    public void With_the_first_branch_heavier_work_is_the_sum_and_chain_goes_through_it()
    {
        var costs = new Dictionary<string, double> { ["A"] = 1.0, ["B"] = 3.0, ["C"] = 1.0, ["D"] = 1.0 };
        var (work, chain) = PlanWork.Of(Diamond(), s => costs[s.Id]);

        Assert.Equal(6.0, work);
        Assert.Equal(5.0, chain);
    }

    [Fact]
    public void With_the_second_branch_heavier_work_is_the_sum_and_chain_goes_through_it()
    {
        var costs = new Dictionary<string, double> { ["A"] = 1.0, ["B"] = 1.0, ["C"] = 2.0, ["D"] = 1.0 };
        var (work, chain) = PlanWork.Of(Diamond(), s => costs[s.Id]);

        Assert.Equal(5.0, work);
        Assert.Equal(4.0, chain);
    }
}