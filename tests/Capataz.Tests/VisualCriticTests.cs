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
        var health = new Health("gemini");
        var critic = Critic(health, new Budget(refuse: false), gemini, claude);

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

        var verdict = await Critic(new Health("gemini"), new Budget(refuse: true), gemini, claude)
            .ReviewAsync(Request, CancellationToken.None);

        Assert.Null(verdict.Review);
        Assert.Equal("gemini: paused after failures (429 rate limit); claude: claude budget reached", verdict.Skipped);
        Assert.Null(gemini.Request);
        Assert.Null(claude.Request);
    }

    [Fact]
    public async Task A_failed_call_counts_against_the_provider()
    {
        var health = new Health();

        await Critic(health, new Budget(refuse: false), new FakeCompletion("gemini")).ReviewAsync(Request, CancellationToken.None);

        Assert.Equal(["gemini"], health.Failures);
    }

    private const string Approval = """{"approved":true,"summary":"fine","findings":[]}""";

    private static VisualCritic Critic(params ITextCompletion[] providers) =>
        Critic(new Health(), new Budget(refuse: false), providers);

    private static VisualCritic Critic(IWorkerHealth health, IBudgetGuard budget, params ITextCompletion[] providers) =>
        Build.VisualCritic(completions: new TextCompletionRegistry(providers), health: health, budget: budget);

    private sealed class Health(params string[] open) : IWorkerHealth
    {
        public List<string> Successes { get; } = [];
        public List<string> Failures { get; } = [];

        public bool IsAvailable(string worker, string? model = null) => !open.Contains(worker);
        public WorkerHealthStatus GetStatus(string worker, string? model = null) => new(worker, IsAvailable(worker), 1, null, "429 rate limit");
        public bool TryAcquire(string worker, string? model = null) => IsAvailable(worker);
        public void RecordSuccess(string worker, string? model = null) => Successes.Add(worker);
        public void RecordFailure(string worker, string reason, string? model = null) => Failures.Add(worker);
    }

    private sealed class Budget(bool refuse) : IBudgetGuard
    {
        public Task<BudgetDecision> CheckWorkerAsync(string worker, IReadOnlyList<string> allowedWorkers, string? jobId,
            string? subtaskId, bool force, CancellationToken ct) => Decide(worker);

        public Task<BudgetDecision> CheckClaudeCallAsync(string? jobId, bool force, CancellationToken ct) => Decide("claude");

        public Task<BudgetStatus> GetStatusAsync(DateTimeOffset? now, CancellationToken ct) => throw new NotSupportedException();

        private Task<BudgetDecision> Decide(string worker) =>
            Task.FromResult(new BudgetDecision(refuse ? BudgetAction.Refuse : BudgetAction.Allow, worker, refuse ? $"{worker} budget reached" : null));
    }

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
