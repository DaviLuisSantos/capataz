using Capataz.Core.Jobs;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class RaceRosterTests
{
    private static WorkerEntry Entry(string name, int costRank, string? family = null) =>
        new(name, "test", WorkerBilling.Subscription, false, false, [], [], costRank, null, false, false, false, false, ModelFamily: family);

    [Fact]
    public void Pick_takes_the_cheapest_worker_of_each_family_and_orders_by_cost()
    {
        var eligible = new[]
        {
            Entry("claude", 90, "anthropic"),
            Entry("acp-claude", 40, "anthropic"),
            Entry("codex", 20, "openai"),
            Entry("acp-gpt", 20, "openai"),
            Entry("dsh", 10, "deepseek"),
        };

        var picked = RaceRoster.Pick(eligible, 3);

        Assert.NotNull(picked);
        Assert.Equal(["dsh", "acp-gpt", "acp-claude"], picked.Select(e => e.Name));
    }

    [Fact]
    public void Pick_keeps_only_the_n_cheapest_families()
    {
        var eligible = new[] { Entry("claude", 90, "anthropic"), Entry("codex", 20, "openai"), Entry("dsh", 10, "deepseek") };

        var picked = RaceRoster.Pick(eligible, 2);

        Assert.NotNull(picked);
        Assert.Equal(["dsh", "codex"], picked.Select(e => e.Name));
    }

    [Fact]
    public void Pick_is_null_when_there_are_fewer_families_than_contestants()
    {
        var eligible = new[] { Entry("codex", 20, "openai"), Entry("acp-gpt", 30, "openai"), Entry("dsh", 10, "deepseek") };

        Assert.Null(RaceRoster.Pick(eligible, 3));
        Assert.Null(RaceRoster.Pick([], 2));
    }

    [Fact]
    public void A_worker_without_a_family_counts_as_its_own_family()
    {
        var eligible = new[] { Entry("one", 10), Entry("two", 20) };

        var picked = RaceRoster.Pick(eligible, 2);

        Assert.NotNull(picked);
        Assert.Equal(["one", "two"], picked.Select(e => e.Name));
    }

    [Fact]
    public void Plan_has_one_independent_subtask_per_worker_with_the_whole_request()
    {
        var plan = RaceRoster.Plan("  Fix   the\nlogin bug ", ["dsh", "codex", "claude"]);

        Assert.Equal(["race-1", "race-2", "race-3"], plan.Subtasks.Select(s => s.Id));
        Assert.Equal(["dsh", "codex", "claude"], plan.Subtasks.Select(s => s.Worker));
        Assert.All(plan.Subtasks, s =>
        {
            Assert.Equal("Fix the login bug", s.Title);
            Assert.Equal("  Fix   the\nlogin bug ", s.Description);
            Assert.Empty(s.DependsOn);
            Assert.Empty(s.Files);
        });
    }

    [Fact]
    public void Plan_cuts_a_long_title_like_a_plan_less_job()
    {
        var plan = RaceRoster.Plan(new string('x', 200), ["dsh", "codex"]);

        Assert.Equal(80, plan.Subtasks[0].Title.Length);
        Assert.EndsWith("...", plan.Subtasks[0].Title);
    }

    [Fact]
    public void SubtaskId_is_one_based()
    {
        Assert.Equal("race-1", RaceRoster.SubtaskId(1));
        Assert.Equal("race-3", RaceRoster.SubtaskId(3));
    }
}
