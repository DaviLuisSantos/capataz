using Capataz.Core;
using Capataz.Core.Completions;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Privacy;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class PrivacyTests
{
    private static string? Refusal(CapatazOptions options, string repo, string provider, string? model = null) =>
        PrivacyRules.For(options, repo).Refusal(provider, model, choosing: false);

    [Fact]
    public void A_level_allows_only_what_is_known_or_stated_of_a_provider()
    {
        using var repo = new TempDir("capataz-privacy");
        var options = new CapatazOptions();
        Assert.Null(Refusal(options, repo.Path, "groq"));

        options.Privacy.NoTrainingRepos = [repo.Path];
        Assert.Null(Refusal(options, repo.Path, "anthropic"));
        Assert.Null(Refusal(options, repo.Path, "ollama", "qwen3"));
        // Trains, depends on the account, says nothing of it, and never heard of.
        foreach (var name in new[] { "dsh", "codex", "groq", "my-agent" })
            Assert.StartsWith(DataScope.RefusalStart, Refusal(options, repo.Path, name));
        // Stated for one model only: the others of the same provider, and a call that does not say its model, stay out.
        options.Privacy.NoTrainingProviders = ["codex", "openrouter/vendor/model"];
        Assert.Null(Refusal(options, repo.Path, "codex", "gpt-5.3-codex"));
        Assert.Null(Refusal(options, repo.Path, "openrouter", "vendor/model"));
        Assert.NotNull(Refusal(options, repo.Path, "openrouter", "vendor/other"));
        Assert.NotNull(Refusal(options, repo.Path, "openrouter"));

        options.Privacy.LocalOnlyRepos = [Path.GetFileName(repo.Path)];
        Assert.Null(Refusal(options, repo.Path, "ollama", "qwen3"));
        Assert.NotNull(Refusal(options, repo.Path, "ollama", "glm-5:cloud"));
        Assert.NotNull(Refusal(options, repo.Path, "anthropic"));
        Assert.NotNull(Refusal(options, repo.Path, "codex"));
    }

    [Fact]
    public void The_file_of_the_repository_only_tightens_and_a_worktree_follows_its_repository()
    {
        using var root = new TempDir("capataz-privacy");
        var repo = Directory.CreateDirectory(Path.Combine(root.Path, "repo")).FullName;
        Directory.CreateDirectory(Path.Combine(repo, ".git", "worktrees", "wt"));
        var worktree = Directory.CreateDirectory(Path.Combine(root.Path, "wt")).FullName;
        File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {Path.Combine(repo, ".git", "worktrees", "wt")}\n");
        var file = Path.Combine(repo, ".capataz.json");
        var options = new CapatazOptions();

        File.WriteAllText(file, """{ "privacy": { "providers": ["anthropic", "groq"] } }""");
        Assert.Null(Refusal(options, worktree, "groq"));
        Assert.NotNull(Refusal(options, worktree, "claude"));

        options.Privacy.LocalOnlyRepos = [repo];
        File.WriteAllText(file, """{ "privacy": { "level": "any" } }""");
        Assert.NotNull(Refusal(options, worktree, "anthropic"));

        // A level written wrong, or a file that cannot be read, may be a limit: nothing goes out.
        options.Privacy.LocalOnlyRepos = [];
        foreach (var text in new[] { """{ "privacy": { "level": "no-trainning" } }""", "{ not json" })
        {
            File.WriteAllText(file, text);
            Assert.NotNull(Refusal(options, worktree, "anthropic"));
            Assert.Null(Refusal(options, worktree, "ollama", "qwen3"));
        }
    }

    [Fact]
    public async Task A_call_out_of_the_level_is_not_made_and_the_ones_made_are_recorded_once()
    {
        using var repo = new TempDir("capataz-privacy");
        var options = new CapatazOptions();
        options.Privacy.LocalOnlyRepos = [repo.Path];
        var outside = new FakeCompletion("gemini", "{}");
        var local = new FakeCompletion("ollama", "{}");
        var registry = new TextCompletionRegistry([outside, local], options);
        var request = new TextCompletionRequest("code", "{}", TimeSpan.FromSeconds(5));
        var recorded = new List<DataSent>();

        // A call that does not say its repository is not safe while one is limited.
        Assert.True((await registry.Find("ollama")!.CompleteAsync(request, default)).NotRun);
        using (DataScope.Enter(options, repo.Path, sent => { recorded.Add(sent); return Task.CompletedTask; }))
        {
            Assert.False(registry.Find("gemini")!.IsAvailable);
            Assert.StartsWith(DataScope.RefusalStart, (await registry.Find("gemini")!.CompleteAsync(request, default)).Error);
            Assert.True((await registry.Find("ollama")!.CompleteAsync(request, default)).Success);
            Assert.True((await registry.Find("ollama")!.CompleteAsync(request, default)).Success);
        }
        Assert.Equal([new DataSent("ollama")], recorded);
        Assert.Null(outside.Request);
    }

    /// <summary>
    /// The worker the user stated to be local fails the tests, and so does its repair: neither the escalation nor another
    /// worker gets the code. The same repository with a plan to make stops without asking any lead.
    /// </summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_local_only_repository_calls_nobody_outside_also_when_it_fails_and_is_repaired()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var factory = new CapatazFactory();
        factory.Settings["Capataz:Privacy:LocalOnlyRepos:0"] = repo.Path;
        factory.Settings["Capataz:Privacy:LocalProviders:0"] = "fake-stubborn";
        using var client = factory.CreateClient();
        object Body(bool skipPlan) => new
        {
            repoPath = repo.Path, prompt = "Build the thing", testCommand = "git cat-file -e HEAD:fixed.txt", skipPlan,
            allowedWorkers = new[] { "fake-stubborn" },
        };

        var job = await client.WaitForJobTerminalAsync((await client.CreateJobAsync(Body(skipPlan: true))).Id);

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.True(factory.StubbornWorker.Calls > 1);
        Assert.Equal(0, factory.Escalation.Calls);
        Assert.Equal([new DataSent("fake-stubborn")], job.SentTo);

        var planned = await client.WaitForJobTerminalAsync((await client.CreateJobAsync(Body(skipPlan: false))).Id);

        Assert.Equal((JobStatus.Failed, JobScheduler.PrivacyRefused), (planned.Status, planned.FailureKind));
        Assert.Contains(DataScope.RefusalStart, planned.Reason);
        Assert.Empty(factory.Lead.Requests);
        Assert.Empty(planned.SentTo);
    }
}
