using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class DiffCriticTests
{
    private static readonly TimeSpan TestTimeout = TestTimeouts.Flow;

    [Fact]
    public void ChooseProvider_swaps_to_fallback_when_primary_matches_executed_worker()
    {
        var opts = new CriticOptions { Provider = "codex", FallbackProvider = "claude" };

        Assert.Equal("codex", DiffCritic.ChooseProvider("dsh", opts));
        Assert.Equal("claude", DiffCritic.ChooseProvider("codex", opts));
    }

    [Theory]
    [InlineData("acp-gpt", "codex", "claude", "claude")]   // primary of the same family: fallback of another one
    [InlineData("dsh", "codex", "claude", "codex")]        // primary of another family: kept
    [InlineData("acp-gpt", "codex", "other-gpt", "codex")] // fallback of the same family: rule by name
    [InlineData("codex", "codex", "other-gpt", "other-gpt")]
    [InlineData("acp-gpt", "codex", null, "codex")]
    public void ChooseProvider_prefers_a_reviewer_of_another_family(
        string executed, string primary, string? fallback, string expected)
    {
        var opts = new CriticOptions { Provider = primary, FallbackProvider = fallback! };
        static string FamilyOf(string worker) => worker switch
        {
            "codex" or "acp-gpt" or "other-gpt" => "openai",
            "claude" => "anthropic",
            _ => worker,
        };

        Assert.Equal(expected, DiffCritic.ChooseProvider(executed, opts, FamilyOf));
    }

    [Fact]
    public void ParseReview_reads_findings_from_json_or_fenced_envelope()
    {
        var raw = """
            ```json
            {
              "approved": false,
              "summary": "Missing null check",
              "findings": [
                { "severity": "blocking", "file": "src/App.cs", "message": "NullReferenceException possible" },
                { "severity": "note", "file": "", "message": "Consider renaming helper" }
              ]
            }
            ```
            """;

        var parsed = DiffCritic.ParseReview(raw, "codex", 420);

        Assert.NotNull(parsed);
        Assert.False(parsed.Approved);
        Assert.Equal("codex", parsed.Provider);
        Assert.Equal(420, parsed.DurationMs);
        Assert.Equal("Missing null check", parsed.Summary);
        Assert.Equal(2, parsed.Findings.Count);
        Assert.Equal(("blocking", "src/App.cs", "NullReferenceException possible"),
            (parsed.Findings[0].Severity, parsed.Findings[0].File, parsed.Findings[0].Message));
    }

    [Fact]
    public async Task JobRunner_runs_critic_when_Review_flag_is_true_and_stores_CriticFinished()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();

        var critic = new FakeCritic(new CriticReview(
            false,
            "Found one issue",
            [new CriticFinding("warning", "a.txt", "Add trailing newline")],
            "codex",
            150));

        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Add a.txt", configure: j => j with
        {
            SkipPlan = true,
            AllowedWorkers = ["fake"],
            Review = true,
        });

        var runner = h.CreateJobRunner(new FakeLead(), critic: critic);
        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Single(critic.Calls);
        Assert.Contains("a.txt", critic.Calls[0].Diff);
        var state = JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);
        Assert.True(state.Review);
        Assert.NotNull(state.ReviewResult);
        Assert.Equal("Found one issue", state.ReviewResult.Summary);
        Assert.Single(state.ReviewResult.Findings);
    }

    private sealed class FakeCritic(CriticReview review) : IDiffCritic
    {
        public List<CriticRequest> Calls { get; } = [];

        public Task<CriticReview?> ReviewAsync(CriticRequest request, CancellationToken ct)
        {
            Calls.Add(request);
            return Task.FromResult<CriticReview?>(review);
        }
    }
}
