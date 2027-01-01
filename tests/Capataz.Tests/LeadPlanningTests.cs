using System.Text.Json;
using System.Text.Json.Nodes;
using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>Plan cache key, plan schema limits, the cache write split and the claude auth status of the doctor.</summary>
public class LeadPlanningTests
{
    private sealed class UncalledLead : ILead
    {
        public string Name => "uncalled";
        public int Calls { get; private set; }
        public Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
        {
            Calls++;
            throw new InvalidOperationException("Seed teams must not call the lead.");
        }
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Seed_teams_plan_without_the_lead_and_captain_prompts_include_roles()
    {
        await using var harness = await CoreHarness.CreateAsync();
        using var folder = new TempDir();
        harness.Options.Memory.Enabled = false;
        var profile = new TeamProfile("seed", TeamModes.Seed, Members: [new("author", "developer", "Implement and verify", "fake")],
            SeedTasks: [new("main", "Implement feature", "Add the requested feature", ["src/feature.cs"], Acceptance: "Feature passes verification")]);
        harness.Options.Team.Profiles["seed"] = profile;
        var lead = new UncalledLead();
        var job = new JobCreated(folder.Path, "Implement feature", null, null, ["fake"], "HEAD", "base", true, Profile: "seed");
        await harness.Store.AppendAsync("seed-team", JobEventTypes.JobCreated, job, new EventScope("seed-team", null));
        await harness.CreateJobRunner(lead).RunAsync("seed-team", job, CancellationToken.None, CancellationToken.None);
        var events = await harness.Store.ReadJobAsync("seed-team");
        var plan = Assert.Single(events.Where(item => item.Type == JobEventTypes.PlanCreated)).GetPayload<PlanCreated>().Plan;
        Assert.Equal(0, lead.Calls);
        Assert.Equal("author", Assert.Single(plan.Subtasks).Assignee);
        Assert.Contains(events, item => item.Type == JobEventTypes.TeamCreated);
        var prompt = LeadPrompt.Build(new LeadRequest(folder.Path, "Implement feature", ["fake"], null, null,
            Team: profile with { Mode = TeamModes.Captain }));
        Assert.Contains("author", prompt);
        Assert.Contains("developer", prompt);
        Assert.Contains("Implement and verify", prompt);
    }

    private static string Key(string prompt, string commit = "abc123", string[]? workers = null, string model = "sonnet") =>
        PlanCache.Key(prompt, commit, workers ?? ["dsh", "codex"], "claude", model, "dotnet build");

    [Fact]
    public void The_plan_key_ignores_whitespace_and_worker_order_but_not_the_request_commit_workers_or_model()
    {
        var key = Key("Add a Slug.Truncate method");
        Assert.StartsWith("plan-", key);
        Assert.Equal(key, Key("  Add a  Slug.Truncate\tmethod \r\n\r\n"));
        Assert.Equal(key, Key("Add a Slug.Truncate method", workers: ["codex", "DSH"]));

        Assert.NotEqual(key, Key("Add a Slug.Pad method"));
        Assert.NotEqual(key, Key("add a slug.truncate method"));
        Assert.NotEqual(key, Key("Add a Slug.Truncate method", commit: "def456"));
        Assert.NotEqual(key, PlanCache.Key("Add a Slug.Truncate method", "abc123", ["dsh", "codex"], "claude", "sonnet", "dotnet build", repo: "c:/other"));
        Assert.NotEqual(key, Key("Add a Slug.Truncate method", workers: ["dsh"]));
        Assert.NotEqual(key, Key("Add a Slug.Truncate method", model: "claude-sonnet-5-5"));
        Assert.NotEqual(key, PlanCache.Key("Add a Slug.Truncate method", "abc123", ["dsh", "codex"], "claude", "sonnet", "dotnet build", reproTest: true));
    }

    [Fact]
    public void A_plan_made_under_older_kind_rules_is_not_reused()
    {
        string Key(string? rules) => PlanCache.Key("p", "abc", ["dsh"], "claude", "opus", kind: "motion", kindRules: rules);

        Assert.Equal(Key("large text"), Key("large text"));
        Assert.NotEqual(Key("small text"), Key("large text"));
    }

    private static string KindKey(string? kind) => PlanCache.Key("p", "abc", ["dsh"], "claude", "opus", kind: kind);

    [Fact]
    public void Plans_of_different_kinds_are_never_reused_for_each_other()
    {
        Assert.NotEqual(KindKey("code"), KindKey("motion"));
        Assert.NotEqual(KindKey("motion"), KindKey("document"));
        Assert.Equal(KindKey("motion"), KindKey("Motion"));
    }

    [Fact]
    public void The_key_of_a_code_job_is_the_same_as_before()
    {
        var before = PlanCache.Key("p", "abc", ["dsh"], "claude", "opus");

        Assert.Equal(before, KindKey("code"));
        Assert.Equal(before, KindKey(null));
    }

    [Fact]
    public void A_plan_made_from_other_attached_texts_is_not_reused()
    {
        using var folder = new TempDir();
        IReadOnlyList<WorkspaceAttachment> Files(params (string Name, string Text)[] files) => [.. files.Select((f, i) =>
        {
            var path = Path.Combine(folder.Path, $"{Guid.NewGuid():N}_{f.Name}");
            File.WriteAllText(path, f.Text);
            return new WorkspaceAttachment(f.Name, path);
        })];
        string Key(string? kind, params (string, string)[] files) =>
            PlanCache.Key("p", "abc", ["dsh"], "claude", "opus", kind: kind, texts: WorkspaceAttachments.Fingerprint(Files(files)));

        var key = Key("general", ("a.csv", "1"), ("b.md", "2"));
        Assert.Equal(key, Key("general", ("b.md", "2"), ("a.csv", "1")));
        Assert.NotEqual(key, Key("general", ("a.csv", "9"), ("b.md", "2")));
        Assert.NotEqual(key, Key("general", ("c.csv", "1"), ("b.md", "2")));
        // Text-free plans share a key; the team schema invalidates plans cached under schema version 4.
        Assert.Equal(KindKey("general"), Key("general", ("logo.png", "1")));
        Assert.NotEqual("plan-b7e79e8dca33e58163aea72a73070965", Key("code"));
    }

    [Fact]
    public void The_lead_schema_caps_sizes_above_the_largest_real_plans()
    {
        var schema = JsonNode.Parse(PlanSchema.For(["dsh", "codex"]))!;
        var subtasks = schema["properties"]!["subtasks"]!;
        Assert.Equal(PlanSchema.MaxSubtasks, (int)subtasks["maxItems"]!);
        var props = subtasks["items"]!["properties"]!;
        Assert.Equal(PlanSchema.MaxDescriptionChars, (int)props["description"]!["maxLength"]!);
        Assert.Equal(PlanSchema.MaxFiles, (int)props["files"]!["maxItems"]!);
        Assert.Equal(PlanSchema.MaxSummaryChars, (int)schema["properties"]!["summary"]!["maxLength"]!);

        // The largest real plans: 16 subtasks, descriptions of 4.3k characters, 25 files in one subtask.
        Assert.True(PlanSchema.MaxSubtasks >= 16);
        Assert.True(PlanSchema.MaxDescriptionChars >= 4400);
        Assert.True(PlanSchema.MaxFiles >= 25);
    }

    [Fact]
    public void The_strict_schema_has_no_size_keywords()
    {
        var strict = PlanSchema.ForStrict(["dsh"]);
        Assert.DoesNotContain("maxLength", strict);
        Assert.DoesNotContain("maxItems", strict);
    }

    [Fact]
    public void LeadPlanParser_repairs_fences_trailing_commas_and_scalar_arrays()
    {
        const string written = """
            Here is the plan:
            ```json
            {
              "summary": "see https://example.com/a,}", // the reason
              "subtasks": [
                { "id": "a", "title": "Edit a", "description": "d1", "files": "src/A.cs", "dependsOn": "", "contextFiles": "src/B.cs",
                  "acceptance": "ok", "worker": "dsh", },
              ],
            }
            ```
            """;

        var result = LeadPlanParser.FromJson(Capataz.Core.Completions.JsonText.Extract(written), new LeadUsage(null, null, 0, null, false));

        Assert.Null(result.Error);
        Assert.Equal("see https://example.com/a,}", result.Plan!.Summary);
        var subtask = Assert.Single(result.Plan.Subtasks);
        Assert.Equal(["src/A.cs"], subtask.Files);
        Assert.Empty(subtask.DependsOn);
        Assert.Equal(["src/B.cs"], subtask.ContextFiles);
        Assert.NotNull(LeadPlanParser.FromJson("{ \"subtasks\": [", new LeadUsage(null, null, 0, null, false)).Error);
    }

    [Fact]
    public void PlanValidator_synthesizes_acceptance_when_verification_command_exists()
    {
        var plan = new Plan([new Subtask("a", "Edit a", "Do the thing", ["a.cs"], [], "do the thing ", "dsh")]);

        Assert.False(PlanValidator.Validate(plan, ["dsh"]).IsValid);
        var checkedPlan = PlanValidator.Validate(plan, ["dsh"], verified: true);
        Assert.True(checkedPlan.IsValid, string.Join("; ", checkedPlan.Errors));
        Assert.Equal(PlanValidator.VerifiableAcceptance, checkedPlan.Plan!.Subtasks[0].Acceptance);
    }

    [Fact]
    public void The_parser_accepts_a_plan_larger_than_the_schema_caps()
    {
        var subtasks = Enumerable.Range(1, PlanSchema.MaxSubtasks + 5).Select(i => new
        {
            id = $"T{i}", title = "Edit a", description = new string('d', PlanSchema.MaxDescriptionChars + 100),
            // Only the first subtask exceeds the file cap: the validator compares files pairwise across subtasks.
            files = Enumerable.Range(0, i == 1 ? PlanSchema.MaxFiles + 1 : 1).Select(f => $"f{i}-{f}.cs").ToArray(),
            dependsOn = Array.Empty<string>(), acceptance = "ok", worker = "dsh",
        }).ToArray();
        var json = JsonSerializer.Serialize(new { summary = "s", subtasks });

        var result = LeadPlanParser.FromJson(json, new LeadUsage(null, null, 0, null, false));

        Assert.Null(result.Error);
        Assert.Equal(PlanSchema.MaxSubtasks + 5, result.Plan!.Subtasks.Count);
        Assert.True(PlanValidator.Validate(result.Plan, ["dsh"], fileExists: _ => true).IsValid);
    }

    [Fact]
    public void The_worker_parses_the_cache_write_split()
    {
        var output = "{\"type\":\"result\",\"is_error\":false,\"result\":\"ok\",\"usage\":{\"input_tokens\":1," +
            "\"cache_creation_input_tokens\":30,\"cache_read_input_tokens\":5,\"output_tokens\":2," +
            "\"cache_creation\":{\"ephemeral_5m_input_tokens\":10,\"ephemeral_1h_input_tokens\":20}}}";
        var parsed = ClaudeWorker.Parse(output);
        Assert.Equal(new TokenUsage(36, 5, 30, 2, 0, 10, 20), parsed.Tokens);
    }

    [Fact]
    public void The_cache_write_split_is_optional_in_persisted_json()
    {
        var old = JsonSerializer.Deserialize<TokenUsage>(
            "{\"inputTokens\":3,\"cachedInputTokens\":1,\"cacheWriteInputTokens\":2,\"outputTokens\":4,\"reasoningOutputTokens\":0}",
            CapatazJson.Options)!;
        Assert.Null(old.CacheWrite5mInputTokens);
        Assert.Null(old.CacheWrite1hInputTokens);
        Assert.DoesNotContain("cacheWrite1h", JsonSerializer.Serialize(old, CapatazJson.Options));

        var split = new TokenUsage(3, 1, 2, 4, 0, 0, 2);
        var json = JsonSerializer.Serialize(split, CapatazJson.Options);
        Assert.Contains("\"cacheWrite1hInputTokens\":2", json);
        Assert.Equal(split, JsonSerializer.Deserialize<TokenUsage>(json, CapatazJson.Options));

        Assert.Equal(new TokenUsage(6, 2, 4, 8, 0, 0, 2), old.Add(split));
        Assert.Null(old.Add(old).CacheWrite1hInputTokens);
    }

    [Fact]
    public void Doctor_describes_the_claude_login_without_the_account()
    {
        var json = "{\"loggedIn\":true,\"authMethod\":\"claude.ai\",\"apiProvider\":\"firstParty\"," +
            "\"email\":\"someone@example.com\",\"orgId\":\"org-1\",\"orgName\":\"Acme\",\"subscriptionType\":\"max\"}";
        var text = Doctor.DescribeClaudeAuth(json);
        Assert.Equal("logged in (claude.ai, max)", text);
        Assert.DoesNotContain("example.com", text);

        Assert.Equal("not logged in", Doctor.DescribeClaudeAuth("{\"loggedIn\":false}"));
        Assert.Equal("logged in", Doctor.DescribeClaudeAuth("{\"loggedIn\":true}"));
        Assert.Null(Doctor.DescribeClaudeAuth("error: unknown command 'auth'"));
        Assert.Null(Doctor.DescribeClaudeAuth("{\"something\":1}"));
        Assert.Null(Doctor.DescribeClaudeAuth(""));
    }

    [Fact]
    public async Task PlanCache_skips_cancelled_jobs_and_reuses_completed_jobs()
    {
        await using var h = await CoreHarness.CreateAsync();
        const string key = "plan-test-cancel-check";
        var plan = new Plan([new Subtask("impl", "T", "D", ["a.txt"], [], "ok", "opencode")]);

        // Job 1 completed with this key -> reusable.
        var completedJob = "job-completed-1";
        await h.Store.AppendAsync(completedJob, JobEventTypes.PlanCreated,
            new PlanCreated(1, plan, [], [], key), new EventScope(completedJob, null), CancellationToken.None);
        await h.Store.AppendAsync(completedJob, JobEventTypes.JobCompleted,
            new JobCompleted(false, ["impl"], []), new EventScope(completedJob, null), CancellationToken.None);

        var hit1 = await PlanCache.FindAsync(h.Store, key, "job-new-1", DateTimeOffset.UtcNow.AddDays(-1), CancellationToken.None);
        Assert.NotNull(hit1);
        Assert.Equal(completedJob, hit1!.Value.JobId);

        // Newer Job 2 with the same key was cancelled -> must NOT reuse.
        var cancelledJob = "job-cancelled-2";
        await h.Store.AppendAsync(cancelledJob, JobEventTypes.PlanCreated,
            new PlanCreated(1, plan, [], [], key), new EventScope(cancelledJob, null), CancellationToken.None);
        await h.Store.AppendAsync(cancelledJob, JobEventTypes.JobCancelled,
            new JobCancelled("cancelled", []), new EventScope(cancelledJob, null), CancellationToken.None);

        var hit2 = await PlanCache.FindAsync(h.Store, key, "job-new-2", DateTimeOffset.UtcNow.AddDays(-1), CancellationToken.None);
        Assert.Null(hit2);
    }
}
