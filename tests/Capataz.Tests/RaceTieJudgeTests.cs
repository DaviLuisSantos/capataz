using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Jobs;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class RaceTieJudgeTests
{
    private sealed class FakeRunner(string? answer)
    {
        public List<(string Provider, string Prompt)> Calls { get; } = [];

        public Task<string?> Run(string provider, string repo, string prompt, string schema, CancellationToken ct)
        {
            Calls.Add((provider, prompt));
            return Task.FromResult(answer);
        }
    }

    private static RaceTieJudge Judge(FakeRunner runner) =>
        Build.RaceTieJudge(Options.Create(new CapatazOptions()), runner.Run);

    private static RaceTieRequest Request(params string[] excluded) => new(
        "repo", "make x into y",
        [new("c1", "codex", "DIFF-ONE"), new("c2", "claude", "DIFF-TWO"), new("c3", "dsh", "DIFF-THREE")],
        excluded);

    [Fact]
    public async Task Label_maps_back_to_the_right_candidate_id()
    {
        var runner = new FakeRunner("{\"winner\":\"B\",\"reason\":\"smaller\"}");

        var verdict = await Judge(runner).PickAsync(Request("codex"), CancellationToken.None);

        Assert.NotNull(verdict);
        Assert.Equal("c2", verdict.WinnerId);
        Assert.Equal("smaller", verdict.Reason);
        Assert.Equal(runner.Calls[0].Provider, verdict.Judge);
    }

    [Fact]
    public async Task Winner_is_read_inside_text_around_the_json()
    {
        var runner = new FakeRunner("Here is my pick:\n{\"winner\":\"C\",\"reason\":\"clean\"}\nDone.");

        var verdict = await Judge(runner).PickAsync(Request("codex"), CancellationToken.None);

        Assert.Equal("c3", verdict?.WinnerId);
    }

    [Fact]
    public async Task Excluded_family_is_never_chosen()
    {
        var runner = new FakeRunner("{\"winner\":\"A\",\"reason\":\"x\"}");

        // codex is openai, claude is anthropic: only dsh (deepseek) is left.
        var verdict = await Judge(runner).PickAsync(Request("codex", "claude"), CancellationToken.None);

        Assert.Equal("dsh", Assert.Single(runner.Calls).Provider);
        Assert.Equal("dsh", verdict?.Judge);
    }

    [Fact]
    public async Task Judge_comes_from_another_family_than_a_single_excluded_worker()
    {
        var runner = new FakeRunner("{\"winner\":\"A\",\"reason\":\"x\"}");

        await Judge(runner).PickAsync(Request("claude"), CancellationToken.None);

        Assert.NotEqual("claude", Assert.Single(runner.Calls).Provider);
    }

    [Fact]
    public async Task Null_when_only_excluded_families_remain()
    {
        var runner = new FakeRunner("{\"winner\":\"A\",\"reason\":\"x\"}");

        var verdict = await Judge(runner).PickAsync(Request("codex", "claude", "dsh"), CancellationToken.None);

        Assert.Null(verdict);
        Assert.Empty(runner.Calls);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("{\"winner\":\"Z\",\"reason\":\"x\"}")]
    [InlineData("{\"winner\":\"AB\",\"reason\":\"x\"}")]
    [InlineData("{\"reason\":\"no winner\"}")]
    [InlineData("[1,2]")]
    [InlineData("")]
    public async Task Invalid_answer_gives_null(string answer)
    {
        var verdict = await Judge(new FakeRunner(answer)).PickAsync(Request("codex"), CancellationToken.None);

        Assert.Null(verdict);
    }

    [Fact]
    public async Task Runner_failure_gives_null()
    {
        var judge = Build.RaceTieJudge(Options.Create(new CapatazOptions()),
            (_, _, _, _, _) => throw new InvalidOperationException("boom"));

        Assert.Null(await judge.PickAsync(Request("codex"), CancellationToken.None));
    }

    [Fact]
    public async Task Prompt_shows_the_candidates_in_the_received_order()
    {
        var runner = new FakeRunner("{\"winner\":\"A\",\"reason\":\"x\"}");
        var request = new RaceTieRequest("repo", "the request",
            [new("z", "codex", "SECOND-ID-DIFF"), new("a", "dsh", "FIRST-ID-DIFF")], ["claude"]);

        var verdict = await Judge(runner).PickAsync(request, CancellationToken.None);

        var prompt = runner.Calls[0].Prompt;
        Assert.Contains("the request", prompt);
        var a = prompt.IndexOf("Candidate A", StringComparison.Ordinal);
        var b = prompt.IndexOf("Candidate B", StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a);
        Assert.True(prompt.IndexOf("SECOND-ID-DIFF", StringComparison.Ordinal) is var d1 && d1 > a && d1 < b);
        Assert.True(prompt.IndexOf("FIRST-ID-DIFF", StringComparison.Ordinal) > b);
        Assert.Equal("z", verdict?.WinnerId);
    }

    [Fact]
    public async Task Claude_envelope_is_unwrapped()
    {
        var runner = new FakeRunner("{\"type\":\"result\",\"result\":\"{\\\"winner\\\":\\\"B\\\",\\\"reason\\\":\\\"ok\\\"}\"}");

        var verdict = await Judge(runner).PickAsync(Request("codex"), CancellationToken.None);

        Assert.Equal("c2", verdict?.WinnerId);
    }

    [Fact]
    public async Task Disabled_provider_is_skipped_by_tie_judge()
    {
        var runner = new FakeRunner("{\"winner\":\"A\",\"reason\":\"ok\"}");
        var options = new CapatazOptions
        {
            Workers = { ["codex"] = new WorkerEntryOptions { Enabled = false } },
        };
        options.Critic.Provider = "codex";
        options.Critic.FallbackProvider = "dsh";
        var judge = Build.RaceTieJudge(Options.Create(options), runner.Run);

        // Neither codex nor dsh is in excluded, yet disabled codex must be skipped in favor of dsh.
        var verdict = await judge.PickAsync(Request("claude"), CancellationToken.None);

        Assert.NotNull(verdict);
        Assert.Equal("dsh", Assert.Single(runner.Calls).Provider);
        Assert.Equal("dsh", verdict.Judge);
    }
}
