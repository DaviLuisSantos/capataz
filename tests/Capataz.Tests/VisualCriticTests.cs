using Capataz.Core;
using Capataz.Core.Completions;
using Capataz.Core.Jobs;
using Capataz.Core.Media;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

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

    private static VisualCritic Critic(params ITextCompletion[] providers) =>
        new(new TextCompletionRegistry(providers), Options.Create(new CapatazOptions()), NullLogger<VisualCritic>.Instance);

    private sealed class FakeCompletion(string name, string? answer = null, bool available = true, bool images = true)
        : ITextCompletion
    {
        public string Name => name;
        public bool IsAvailable => available;
        public bool AcceptsImages => images;
        public TextCompletionRequest? Request { get; private set; }

        public Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct)
        {
            Request = request;
            return Task.FromResult(new TextCompletionResult(answer is not null, answer, null, 0m, null, answer));
        }
    }
}
