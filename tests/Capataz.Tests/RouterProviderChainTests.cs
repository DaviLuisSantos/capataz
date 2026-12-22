using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class RouterProviderChainTests
{
    private const string Valid =
        "{\"question\":false,\"worker\":\"codex\",\"effort\":\"medium\",\"plan\":false,\"confident\":true,\"reason\":\"direct change\"}";

    private sealed class FakeGeminiClient : IGeminiClient
    {
        public bool IsAvailable { get; set; } = true;
        public string DefaultModel { get; set; } = "gemini-4-hydrogen";
        public string RouterModel { get; set; } = "gemini-3.8-flash";
        public string CriticModel { get; set; } = "gemini-4-hydrogen";
        public string ResearchModel { get; set; } = "gemini-3.8-flash";
        public Func<GeminiResponse>? Handler { get; set; }
        public int Calls { get; private set; }

        public Task<GeminiResponse> GenerateAsync(
            string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct,
            string? model = null, bool googleSearch = false, string? thinkingLevel = null,
            IReadOnlyList<string>? failover = null, Func<string, ValueTask>? onDelta = null)
        {
            Calls++;
            return Task.FromResult(Handler?.Invoke() ?? new GeminiResponse(null, null, null, 15, [], "no handler"));
        }
    }

    private sealed class FakeOpenRouterClient : IOpenRouterClient
    {
        public bool IsEnabled { get; set; } = true;
        public string Model { get; set; } = "nvidia/nemotron-3-ultra-550b-a55b:free";
        public Func<OpenRouterResponse>? Handler { get; set; }
        public int Calls { get; private set; }

        public Task<OpenRouterResponse> ChatAsync(
            string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null,
            Func<string, ValueTask>? onDelta = null)
        {
            Calls++;
            return Task.FromResult(Handler?.Invoke() ?? new OpenRouterResponse(null, null, 12, null, "no handler", false));
        }
    }

    private sealed class FakeOllamaClient : IOllamaClient
    {
        public bool IsEnabled { get; set; } = true;
        public string Model { get; set; } = "qwen3:8b";
        public Func<OllamaResponse>? Handler { get; set; }
        public int Calls { get; private set; }

        public Task<OllamaResponse> ChatAsync(
            string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null, bool? think = null)
        {
            Calls++;
            return Task.FromResult(Handler?.Invoke() ?? new OllamaResponse(null, null, 12, "no handler"));
        }
    }

    private static WorkerCatalog Catalog() => Build.WorkerCatalog(
        new WorkerRegistry(new[] { "dsh", "codex", "claude" }.Select(n => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = n }))),
        Options.Create(new CapatazOptions()), null, null);

    private static Task<RouteDecision> Decide(ClaudeRouter router) =>
        router.DecideAsync(new RouteRequest("Fix bug in App.cs", "/repo", ["dsh", "codex"], false), CancellationToken.None);

    [Fact]
    public async Task First_provider_that_answers_wins_and_earlier_failures_are_recorded()
    {
        var gemini = new FakeGeminiClient { Handler = () => new GeminiResponse(null, null, null, 15, [], "429 too many requests") };
        var openRouter = new FakeOpenRouterClient
        {
            Handler = () => new OpenRouterResponse(Valid, new TokenUsage(400, 0, 0, 32, 0), 120, "google/gemma-4-31b-it:free", null, false),
        };
        var router = Build.ClaudeRouter(
            new RouterOptions { Providers = ["gemini", "openrouter"] }, Catalog(), gemini: gemini, openRouter: openRouter);

        var d = await Decide(router);

        Assert.Equal(ClaudeRouter.OpenRouterSource, d.Source);
        Assert.Equal("codex", d.Worker);
        Assert.NotNull(d.Attempts);
        Assert.Equal(2, d.Attempts.Count);
        Assert.Equal("gemini", d.Attempts[0].Provider);
        Assert.Contains("429", d.Attempts[0].Error);
        Assert.Equal("openrouter", d.Attempts[1].Provider);
        Assert.Null(d.Attempts[1].Error);
        Assert.Equal(1, gemini.Calls);
        Assert.Equal(1, openRouter.Calls);
    }

    private sealed class FakeCompletion(string name) : Capataz.Core.Completions.ITextCompletion
    {
        public string Name => name;
        public bool IsAvailable => true;
        public string? Model { get; private set; }

        public Task<Capataz.Core.Completions.TextCompletionResult> CompleteAsync(
            Capataz.Core.Completions.TextCompletionRequest request, CancellationToken ct)
        {
            Model = request.Model;
            return Task.FromResult(new Capataz.Core.Completions.TextCompletionResult(true, Valid, null, 0m, null));
        }
    }

    [Fact]
    public async Task A_provider_named_in_the_configuration_can_route()
    {
        var cerebras = new FakeCompletion("cerebras");
        var capataz = new CapatazOptions { OpenAiCompatible = { ["cerebras"] = { Enabled = true, RouterModel = "gpt-oss-120b" } } };
        var router = Build.ClaudeRouter(
            new RouterOptions { Providers = ["cerebras"] }, Catalog(), extra: [cerebras], capataz: capataz);

        var d = await Decide(router);

        Assert.Equal("cerebras", d.Source);
        Assert.Equal("codex", d.Worker);
        Assert.Equal("gpt-oss-120b", cerebras.Model);
    }

    [Fact]
    public async Task A_provider_after_the_winner_is_never_called()
    {
        var gemini = new FakeGeminiClient
        {
            Handler = () => new GeminiResponse(Valid, new TokenUsage(100, 0, 0, 20, 0), 0.0001m, 80, [], null),
        };
        var ollama = new FakeOllamaClient { Handler = () => new OllamaResponse(Valid, null, 10, null) };
        var router = Build.ClaudeRouter(
            new RouterOptions { Providers = ["gemini", "ollama"] }, Catalog(), gemini: gemini, ollama: ollama);

        var d = await Decide(router);

        Assert.Equal(ClaudeRouter.GeminiSource, d.Source);
        Assert.Equal("gemini", Assert.Single(d.Attempts!).Provider);
        Assert.Equal(0, ollama.Calls);
    }

    [Fact]
    public void Legacy_provider_and_fallback_become_the_list()
    {
        var legacy = new RouterOptions { Provider = "gemini", Fallback = "openrouter" };
        Assert.Empty(legacy.Providers);
        Assert.Equal(["gemini", "openrouter"], legacy.EffectiveProviders.ToArray());

        // The list wins over the legacy pair; blanks and repeats are dropped.
        var listed = new RouterOptions { Provider = "claude", Fallback = "codex", Providers = [" Ollama ", "", "gemini", "ollama"] };
        Assert.Equal(["ollama", "gemini"], listed.EffectiveProviders.ToArray());

        // No fallback and the default provider: just the router model.
        Assert.Equal(["claude"], new RouterOptions().EffectiveProviders.ToArray());
    }

    [Fact]
    public async Task Legacy_pair_still_routes_through_the_second_provider()
    {
        var gemini = new FakeGeminiClient();
        var openRouter = new FakeOpenRouterClient
        {
            Handler = () => new OpenRouterResponse(Valid, new TokenUsage(400, 0, 0, 32, 0), 120, null, null, false),
        };
        var router = Build.ClaudeRouter(
            new RouterOptions { Provider = "gemini", Fallback = "openrouter" }, Catalog(), gemini: gemini, openRouter: openRouter);

        var d = await Decide(router);

        Assert.Equal(ClaudeRouter.OpenRouterSource, d.Source);
        Assert.Equal(["gemini", "openrouter"], d.Attempts!.Select(a => a.Provider).ToArray());
    }

    [Fact]
    public async Task All_failing_falls_to_rules_with_every_attempt()
    {
        var gemini = new FakeGeminiClient { Handler = () => new GeminiResponse(null, null, null, 15, [], "429") };
        var openRouter = new FakeOpenRouterClient { Handler = () => new OpenRouterResponse(null, null, 12, null, "quota exhausted", true) };
        var ollama = new FakeOllamaClient { Handler = () => new OllamaResponse(null, null, 12, "connection refused") };
        var router = Build.ClaudeRouter(
            new RouterOptions { Providers = ["gemini", "openrouter", "ollama"] }, Catalog(),
            gemini: gemini, ollama: ollama, openRouter: openRouter);

        var d = await Decide(router);

        Assert.Equal(RuleRouter.Source, d.Source);
        Assert.NotNull(d.Attempts);
        Assert.Equal(3, d.Attempts.Count);
        Assert.All(d.Attempts, a => Assert.NotNull(a.Error));
        Assert.Contains("429", d.Reason);
        Assert.Contains("quota exhausted", d.Reason);
        Assert.Contains("connection refused", d.Reason);
    }
}
