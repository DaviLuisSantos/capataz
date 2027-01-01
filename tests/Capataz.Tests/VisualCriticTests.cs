using Capataz.Core;
using Capataz.Core.Completions;
using Capataz.Core.Contracts;
using Capataz.Core.Jobs;
using Capataz.Core.Media;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public sealed class VisualCriticTests
{
    private static readonly VisualRequest Request =
        new("Make an intro", null, "1. hierarchy", "sheet.png", [new FrameSample(42, 1.4, "intro", "start")]);

    [Fact]
    public void The_first_available_provider_that_takes_images_is_chosen()
    {
        var both = Critic(new FakeCompletion("gemini"), new FakeCompletion("claude"));
        var fallback = Critic(new FakeCompletion("gemini", available: false), new FakeCompletion("claude"));

        Assert.Equal(("gemini", (string?)null), both.Choose());
        Assert.Equal(("claude", (string?)null), fallback.Choose());
    }

    [Fact]
    public async Task A_provider_without_vision_is_never_chosen()
    {
        var blind = new FakeCompletion("gemini", images: false);
        var critic = Critic(blind, new FakeCompletion("claude", images: false));

        Assert.Null(critic.Choose());
        var verdict = await critic.ReviewAsync(Request, CancellationToken.None);
        Assert.Null(verdict.Review);
        Assert.NotNull(verdict.Skipped);
        Assert.Null(blind.Request);
    }

    [Fact]
    public async Task The_review_carries_scene_and_time_of_each_finding()
    {
        var gemini = new FakeCompletion("gemini", """
            {"approved":false,"summary":"weak","findings":[
              {"severity":"blocking","criterion":"legibility","scene":"intro","timeSeconds":1.4,"message":"title fades into the photo"}]}
            """);

        var verdict = await Critic(gemini).ReviewAsync(Request, CancellationToken.None);

        Assert.False(verdict.Review!.Approved);
        var finding = Assert.Single(verdict.Review.Findings);
        Assert.Equal(("legibility", "intro", 1.4), (finding.File, finding.Scene, finding.TimeSeconds));
        Assert.Equal("sheet.png", Assert.Single(gemini.Request!.Images!).Path);
        Assert.Contains("scene \"intro\", 1.4s (start)", gemini.Request.Prompt);
    }

    [Fact]
    public void Text_a_transition_covers_as_the_scene_leaves_is_no_reason_to_reject()
    {
        var prompt = VisualCritic.BuildPrompt(Request with { Frames = [new FrameSample(48, 4.8, "demo", "cut", -0.2)] });

        Assert.Contains("(leaving, 0.2 s before the cut)", prompt);
        Assert.Contains("text it covers or crops is never a reason to reject", prompt);
    }

    [Fact]
    public void An_entrance_frame_alone_is_no_reason_to_reject()
    {
        const string Rule = "never a reason to reject";
        var entrance = new FrameSample(42, 4.2, "demo", "cut", 0.2);

        var prompt = VisualCritic.BuildPrompt(Request with { Frames = [new FrameSample(70, 7, "demo", "middle"), entrance] });

        Assert.Contains("scene \"demo\", 4.2s (entrance, 0.2 s after the cut)", prompt);
        Assert.Contains(Rule, prompt);
        Assert.DoesNotContain(Rule, VisualCritic.BuildPrompt(Request with { Frames = [new FrameSample(0, 0, "p1", "page")] }));
    }

    [Theory]
    [InlineData("I approve it.")]
    [InlineData("""{"summary":"fine","findings":[]}""")]
    [InlineData(null)]
    public async Task An_answer_that_is_not_a_review_is_a_skip_not_an_approval(string? answer)
    {
        var verdict = await Critic(new FakeCompletion("gemini", answer)).ReviewAsync(Request, CancellationToken.None);

        Assert.Null(verdict.Review);
        Assert.NotNull(verdict.Skipped);
    }

    [Fact]
    public async Task When_the_first_provider_fails_the_other_one_reviews()
    {
        var claude = new FakeCompletion("claude", """{"approved":true,"summary":"fine","findings":[]}""");

        var verdict = await Critic(new FakeCompletion("gemini"), claude).ReviewAsync(Request, CancellationToken.None);

        Assert.True(verdict.Review!.Approved);
        Assert.Equal("claude", verdict.Provider);
    }

    [Fact]
    public async Task A_paused_provider_is_not_asked_and_the_other_one_reviews()
    {
        var gemini = new FakeCompletion("gemini", Approval);
        var claude = new FakeCompletion("claude", Approval);
        var health = new CriticHealth("gemini");
        var critic = Critic(health, new CriticBudget(refuse: false), gemini, claude);

        Assert.Equal("claude", critic.Choose()!.Value.Provider);
        var verdict = await critic.ReviewAsync(Request, CancellationToken.None);

        Assert.Equal("claude", verdict.Provider);
        Assert.Null(gemini.Request);
        Assert.Equal(["claude"], health.Successes);
    }

    [Fact]
    public async Task With_one_provider_paused_and_the_other_out_of_budget_the_review_is_skipped_with_both_reasons()
    {
        var gemini = new FakeCompletion("gemini", Approval);
        var claude = new FakeCompletion("claude", Approval);

        var verdict = await Critic(new CriticHealth("gemini"), new CriticBudget(refuse: true), gemini, claude)
            .ReviewAsync(Request, CancellationToken.None);

        Assert.Null(verdict.Review);
        Assert.Equal("gemini: paused after failures (429 rate limit); claude: claude budget reached", verdict.Skipped);
        Assert.Null(gemini.Request);
        Assert.Null(claude.Request);
    }

    [Fact]
    public async Task A_failed_call_counts_against_the_provider()
    {
        var health = new CriticHealth();

        await Critic(health, new CriticBudget(refuse: false), new FakeCompletion("gemini")).ReviewAsync(Request, CancellationToken.None);

        Assert.Equal(["gemini"], health.Failures);
    }

    private const string Approval = """{"approved":true,"summary":"fine","findings":[]}""";

    private static VisualCritic Critic(params ITextCompletion[] providers) =>
        Critic(new CriticHealth(), new CriticBudget(refuse: false), providers);

    private static VisualCritic Critic(IWorkerHealth health, IBudgetGuard budget, params ITextCompletion[] providers) =>
        Build.VisualCritic(completions: new TextCompletionRegistry(providers), health: health, budget: budget);
}
