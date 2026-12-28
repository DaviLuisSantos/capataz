using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class WebResearcherTests
{
    private sealed class FakeGeminiClient : IGeminiClient
    {
        public bool IsAvailable { get; set; } = true;
        public string DefaultModel => "gemini-default";
        public string RouterModel => "gemini-router";
        public string CriticModel => "gemini-critic";
        public string ResearchModel { get; set; } = "gemini-research-test";

        public int Calls { get; private set; }
        public string? LastPrompt { get; private set; }
        public string? LastJsonSchema { get; private set; }
        public TimeSpan LastTimeout { get; private set; }
        public string? LastModel { get; private set; }
        public bool LastGoogleSearch { get; private set; }

        public Func<CancellationToken, Task<GeminiResponse>> Handler { get; set; } =
            _ => Task.FromResult(new GeminiResponse(null, null, null, 0, [], null));

        public Task<GeminiResponse> GenerateAsync(
            string prompt,
            string? jsonSchema,
            TimeSpan timeout,
            CancellationToken ct,
            string? model = null,
            bool googleSearch = false,
            string? thinkingLevel = null,
            IReadOnlyList<string>? failover = null,
            Func<string, ValueTask>? onDelta = null)
        {
            Calls++;
            LastPrompt = prompt;
            LastJsonSchema = jsonSchema;
            LastTimeout = timeout;
            LastModel = model;
            LastGoogleSearch = googleSearch;
            return Handler(ct);
        }
    }

    private sealed class ThrowingWebResearcher(Exception error) : IWebResearcher
    {
        public int Calls { get; private set; }

        public Task<string?> ResearchAsync(string prompt, CancellationToken ct)
        {
            Calls++;
            throw error;
        }
    }

    private static CapatazOptions EnabledOptions(int maxChars = 4000, int timeoutSeconds = 30) => new()
    {
        Lead = new LeadOptions
        {
            WebResearch = true,
            GeminiGoogleSearch = true,
            WebResearchMaxChars = maxChars,
        },
        Gemini = new GeminiOptions
        {
            TimeoutSeconds = timeoutSeconds,
        },
    };

    [Fact]
    public async Task Skips_when_disabled_or_unavailable_or_prompt_needs_no_research()
    {
        var gemini = new FakeGeminiClient();

        // Disabled by Lead.WebResearch = false
        var disabled = new GeminiWebResearcher(gemini, Options.Create(new CapatazOptions
        {
            Lead = new LeadOptions { WebResearch = false, GeminiGoogleSearch = true },
        }));
        Assert.Null(await disabled.ResearchAsync("Check https://example.com/docs for latest version", CancellationToken.None));

        // Disabled by Lead.GeminiGoogleSearch = false
        var noSearch = new GeminiWebResearcher(gemini, Options.Create(new CapatazOptions
        {
            Lead = new LeadOptions { WebResearch = true, GeminiGoogleSearch = false },
        }));
        Assert.Null(await noSearch.ResearchAsync("Check https://example.com/docs for latest version", CancellationToken.None));

        // Gemini client unavailable
        gemini.IsAvailable = false;
        var unavailable = new GeminiWebResearcher(gemini, Options.Create(EnabledOptions()));
        Assert.Null(await unavailable.ResearchAsync("Check https://example.com/docs", CancellationToken.None));

        // Enabled and available, but prompt asks only for local code changes
        gemini.IsAvailable = true;
        Assert.False(GeminiWebResearcher.NeedsExternalResearch(null));
        Assert.False(GeminiWebResearcher.NeedsExternalResearch("   "));
        Assert.False(GeminiWebResearcher.NeedsExternalResearch("Refactor OrderService to validate negative quantities"));
        Assert.Null(await unavailable.ResearchAsync("Refactor OrderService to validate negative quantities", CancellationToken.None));

        Assert.Equal(0, gemini.Calls);
    }

    [Fact]
    public async Task Executes_with_fake_client_and_formats_truncated_content_and_sources()
    {
        var longBody = new string('x', 700);
        var sources = Enumerable.Range(1, 10)
            .Select(i => new GeminiGroundingSource($"Doc {i}", $"https://docs.example.com/{i}"))
            .ToList();

        var gemini = new FakeGeminiClient
        {
            ResearchModel = "gemini-research-fast",
            Handler = _ => Task.FromResult(new GeminiResponse(longBody, null, null, 25, sources, null)),
        };

        var researcher = new GeminiWebResearcher(gemini, Options.Create(EnabledOptions(maxChars: 600, timeoutSeconds: 120)));
        var result = await researcher.ResearchAsync("Consulte a documentação em https://docs.example.com para a latest version", CancellationToken.None);

        Assert.Equal(1, gemini.Calls);
        Assert.True(gemini.LastGoogleSearch);
        Assert.Null(gemini.LastJsonSchema);
        Assert.Equal("gemini-research-fast", gemini.LastModel);
        Assert.Equal(TimeSpan.FromSeconds(45), gemini.LastTimeout);
        Assert.Contains("https://docs.example.com", gemini.LastPrompt);

        Assert.NotNull(result);
        Assert.StartsWith("External web research (Gemini + Google Search):", result);
        Assert.Contains("...[truncated]", result);
        Assert.Contains("Sources:", result);
        Assert.Contains("- Doc 1: https://docs.example.com/1", result);
        Assert.Contains("- Doc 8: https://docs.example.com/8", result);
        Assert.DoesNotContain("Doc 9", result);
    }

    [Fact]
    public async Task Error_or_empty_result_returns_null_without_breaking_planning()
    {
        // API error / empty content from Gemini returns null cleanly.
        var errorGemini = new FakeGeminiClient
        {
            Handler = _ => Task.FromResult(new GeminiResponse(null, null, null, 15, [], "HTTP 503 service unavailable")),
        };
        var researcher = new GeminiWebResearcher(errorGemini, Options.Create(EnabledOptions()));
        Assert.Null(await researcher.ResearchAsync("Search the web for CVE-2026-1234", CancellationToken.None));
        Assert.Equal(1, errorGemini.Calls);

        // Unexpected exception during planning preparation is caught and does not fail planning.
        var throwing = new ThrowingWebResearcher(new HttpRequestException("network unreachable"));
        var prep = new LeadPreparation(
            recall: null!,
            board: null!,
            explorer: null,
            webResearcher: throwing,
            verifier: null!,
            catalog: null,
            options: Options.Create(EnabledOptions()),
            logger: NullLogger.Instance);
        var job = new JobCreated("/repo", "Search the web for release notes", null, null, ["fake"], "HEAD", "abc", false);

        var research = await prep.WebResearchAsync("job-1", job, CancellationToken.None);

        Assert.Null(research);
        Assert.Equal(1, throwing.Calls);

        // Cancellation is propagated rather than swallowed.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelling = new ThrowingWebResearcher(new OperationCanceledException(cts.Token));
        var prepCancel = new LeadPreparation(
            recall: null!,
            board: null!,
            explorer: null,
            webResearcher: cancelling,
            verifier: null!,
            catalog: null,
            options: Options.Create(EnabledOptions()),
            logger: NullLogger.Instance);

        await Assert.ThrowsAsync<OperationCanceledException>(() => prepCancel.WebResearchAsync("job-1", job, cts.Token));
    }
}
