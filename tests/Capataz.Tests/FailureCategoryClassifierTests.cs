using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Tasks;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public sealed class FailureCategoryClassifierTests
{
    [Theory]
    [InlineData("worker_denied: ACP worker requested permission outside worktree or unsafe command.", FailureCategory.Permission)]
    [InlineData("stuck_loop", FailureCategory.Loop)]
    [InlineData("stuck_loop: repeated tool calls detected", FailureCategory.Loop)]
    [InlineData("Worker finished without changing any file.", FailureCategory.NoChanges)]
    [InlineData("Worker timed out after 900s; process tree killed", FailureCategory.Timeout)]
    [InlineData("plan rejected: Lead failed (exit 1): You've hit your 5-hour limit", FailureCategory.Quota)]
    [InlineData("plan rejected: Lead failed (exit 1): You've hit your 5-hour limit · resets 3am (America/Sao_Paulo)", FailureCategory.Quota)]
    [InlineData("plan rejected: gemini free quota blocked: gemini free quota cooldown", FailureCategory.Quota)]
    [InlineData("plan rejected: gemini HTTP 429: Your prepayment credits are depleted.", FailureCategory.Credits)]
    [InlineData("plan rejected: gemini HTTP 429: Your prepayment credits are depleted. Please go to AI Studio", FailureCategory.Credits)]
    [InlineData("subtask main failed: worker_denied: Gemini API HTTP 402 (PaymentRequired): Your prepay", FailureCategory.Credits)]
    [InlineData("subtask main failed: worker_denied: Gemini API HTTP 402 (PaymentRequired): { ... Your prepay ...", FailureCategory.Credits)]
    [InlineData("interrupted (server shutting down)", FailureCategory.Infra)]
    [InlineData("Worker exited with code 1", FailureCategory.Other)]
    [InlineData(null, FailureCategory.Other)]
    [InlineData("", FailureCategory.Other)]
    [InlineData("   ", FailureCategory.Other)]
    public void Classifies_the_reason(string? reason, FailureCategory expected)
    {
        var result = FailureCategoryClassifier.Classify(reason);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("quota reached", FailureCategory.Quota)]
    [InlineData("quota exceeded", FailureCategory.Quota)]
    [InlineData("daily free quota exhausted", FailureCategory.Quota)]
    [InlineData("daily free limit reached", FailureCategory.Quota)]
    [InlineData("free quota blocked", FailureCategory.Quota)]
    [InlineData("free-models-per-day", FailureCategory.Quota)]
    [InlineData("rate limit exceeded: free", FailureCategory.Quota)]
    [InlineData("weekly rate limit", FailureCategory.Quota)]
    [InlineData("100% used", FailureCategory.Quota)]
    [InlineData("enforced_spend_limit_reached", FailureCategory.Quota)]
    [InlineData("spend limit", FailureCategory.Quota)]
    [InlineData("billing_error", FailureCategory.Quota)]
    [InlineData("account_on_hold", FailureCategory.Quota)]
    [InlineData("insufficient balance", FailureCategory.Quota)]
    [InlineData("sem saldo", FailureCategory.Quota)]
    public void Quota_patterns_are_classified_as_quota(string pattern, FailureCategory expected)
    {
        var result = FailureCategoryClassifier.Classify(pattern);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("prepayment credits are depleted", FailureCategory.Credits)]
    [InlineData("your prepay", FailureCategory.Credits)]
    [InlineData("credit balance is too low", FailureCategory.Credits)]
    [InlineData("insufficient credits", FailureCategory.Credits)]
    [InlineData("billing hard limit", FailureCategory.Credits)]
    [InlineData("worker_out_of_credit", FailureCategory.Credits)]
    public void Credits_patterns_are_classified_as_credits(string pattern, FailureCategory expected)
    {
        var result = FailureCategoryClassifier.Classify(pattern);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void Http_402_is_credits()
    {
        var result = FailureCategoryClassifier.Classify("HTTP 402: Your prepayment credits are depleted");
        Assert.Equal(FailureCategory.Credits, result);
    }

    [Fact]
    public void Http_429_with_credit_language_is_credits()
    {
        var result = FailureCategoryClassifier.Classify("HTTP 429: Your prepayment credits are depleted. Please go to AI Studio");
        Assert.Equal(FailureCategory.Credits, result);
    }

    [Fact]
    public void Http_429_without_credit_language_is_quota()
    {
        var result = FailureCategoryClassifier.Classify("HTTP 429: rate limit exceeded");
        Assert.Equal(FailureCategory.Quota, result);
    }

    [Theory]
    [InlineData("worker_denied: acp worker requested permission outside worktree", FailureCategory.Permission)]
    [InlineData("worker_denied: acp worker requested permission", FailureCategory.Permission)]
    [InlineData("unsafe command", FailureCategory.Permission)]
    [InlineData("permission denied", FailureCategory.Permission)]
    [InlineData("unauthorized command", FailureCategory.Permission)]
    [InlineData("refused to run", FailureCategory.Permission)]
    [InlineData("command not allowed", FailureCategory.Permission)]
    public void Permission_patterns_are_classified_as_permission(string pattern, FailureCategory expected)
    {
        var result = FailureCategoryClassifier.Classify(pattern);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("stuck_loop", FailureCategory.Loop)]
    [InlineData("stuck loop", FailureCategory.Loop)]
    [InlineData("repeated tool", FailureCategory.Loop)]
    [InlineData("max_steps", FailureCategory.Loop)]
    [InlineData("step limit reached", FailureCategory.Loop)]
    public void Loop_patterns_are_classified_as_loop(string pattern, FailureCategory expected)
    {
        var result = FailureCategoryClassifier.Classify(pattern);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("worker finished without changing any file", FailureCategory.NoChanges)]
    [InlineData("no files changed", FailureCategory.NoChanges)]
    [InlineData("no_changes", FailureCategory.NoChanges)]
    [InlineData("no changes made", FailureCategory.NoChanges)]
    public void NoChanges_patterns_are_classified_as_no_changes(string pattern, FailureCategory expected)
    {
        var result = FailureCategoryClassifier.Classify(pattern);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("worker timed out after 900s", FailureCategory.Timeout)]
    [InlineData("timed out after 300s", FailureCategory.Timeout)]
    [InlineData("process tree killed", FailureCategory.Timeout)]
    [InlineData("timeout", FailureCategory.Timeout)]
    public void Timeout_patterns_are_classified_as_timeout(string pattern, FailureCategory expected)
    {
        var result = FailureCategoryClassifier.Classify(pattern);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("interrupted (server shutting down)", FailureCategory.Infra)]
    [InlineData("server shutting down", FailureCategory.Infra)]
    [InlineData("service unavailable", FailureCategory.Infra)]
    [InlineData("overloaded", FailureCategory.Infra)]
    [InlineData("connection refused", FailureCategory.Infra)]
    [InlineData("econnrefused", FailureCategory.Infra)]
    [InlineData("provider down", FailureCategory.Infra)]
    [InlineData("gemini timed out", FailureCategory.Infra)]
    [InlineData("gemini failed:", FailureCategory.Infra)]
    [InlineData("gemini api timed out", FailureCategory.Infra)]
    [InlineData("openrouter timed out", FailureCategory.Infra)]
    [InlineData("openrouter failed", FailureCategory.Infra)]
    [InlineData("lead timed out", FailureCategory.Infra)]
    [InlineData("lead failed:", FailureCategory.Infra)]
    public void Infra_patterns_are_classified_as_infra(string pattern, FailureCategory expected)
    {
        var result = FailureCategoryClassifier.Classify(pattern);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void Unknown_reason_is_other()
    {
        var result = FailureCategoryClassifier.Classify("some completely unknown error that matches nothing");
        Assert.Equal(FailureCategory.Other, result);
    }

    [Fact]
    public void Credits_wins_over_quota_for_429_with_credit_language()
    {
        // The specific cause (credits) wins over the 429 status
        var result = FailureCategoryClassifier.Classify("plan rejected: gemini HTTP 429: Your prepayment credits are depleted. Please go to AI Studio");
        Assert.Equal(FailureCategory.Credits, result);
    }

    [Fact]
    public void Specific_cause_wins_over_worker_denied()
    {
        // "subtask main failed: worker_denied: Gemini API HTTP 402 ... Your prepay ..." -> credits (the specific cause wins over worker_denied)
        var result = FailureCategoryClassifier.Classify("subtask main failed: worker_denied: Gemini API HTTP 402 (PaymentRequired): { ... Your prepay ...");
        Assert.Equal(FailureCategory.Credits, result);
    }

    [Fact]
    public void Worker_denied_with_permission_is_permission()
    {
        var result = FailureCategoryClassifier.Classify("worker_denied: ACP worker requested permission outside worktree or unsafe command.");
        Assert.Equal(FailureCategory.Permission, result);
    }

    [Theory]
    [InlineData(FailureCategory.Quota, "quota")]
    [InlineData(FailureCategory.Credits, "credits")]
    [InlineData(FailureCategory.Permission, "permission")]
    [InlineData(FailureCategory.Loop, "loop")]
    [InlineData(FailureCategory.NoChanges, "no_changes")]
    [InlineData(FailureCategory.Timeout, "timeout")]
    [InlineData(FailureCategory.Infra, "infra")]
    [InlineData(FailureCategory.Other, "other")]
    public void Event_payloads_serialize_category_as_snake_case(FailureCategory category, string expectedJsonValue)
    {
        var jobJson = JsonSerializer.Serialize(new JobFailed("reason", [], Category: category), CapatazJson.Options);
        using var jobDoc = JsonDocument.Parse(jobJson);
        Assert.Equal(expectedJsonValue, jobDoc.RootElement.GetProperty("category").GetString());

        var taskJson = JsonSerializer.Serialize(new TaskFailed("reason", category), CapatazJson.Options);
        using var taskDoc = JsonDocument.Parse(taskJson);
        Assert.Equal(expectedJsonValue, taskDoc.RootElement.GetProperty("category").GetString());
    }

    [Fact]
    public void Legacy_events_without_category_classify_from_reason_on_read()
    {
        var t0 = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var legacyJobPayload = JsonDocument.Parse("""{"reason":"stuck_loop","completedSubtasks":[]}""").RootElement;
        var legacyTaskPayload = JsonDocument.Parse("""{"reason":"Worker finished without changing any file."}""").RootElement;

        var jobCreated = new TaskEvent(1, "j1", 1, JobEventTypes.JobCreated, t0,
            JsonSerializer.SerializeToElement(new JobCreated("C:/repo", "fix", null, null, ["codex"], "HEAD", "abc123", false), CapatazJson.Options),
            JobId: "j1");
        var jobFailedEvent = new TaskEvent(2, "j1", 2, JobEventTypes.JobFailed, t0.AddSeconds(5), legacyJobPayload, JobId: "j1");

        Assert.Equal(FailureCategory.Loop, jobFailedEvent.GetPayload<JobFailed>().Category);
        var jobState = JobProjection.Fold([jobCreated, jobFailedEvent], t0.AddSeconds(10));
        Assert.Equal(FailureCategory.Loop, jobState.FailureCategory);

        var taskCreated = new TaskEvent(1, "t1", 1, EventTypes.TaskCreated, t0,
            JsonSerializer.SerializeToElement(new TaskCreated("C:/repo", "fix", "codex", null, 600, "HEAD", "abc123"), CapatazJson.Options));
        var taskFailedEvent = new TaskEvent(2, "t1", 2, EventTypes.TaskFailed, t0.AddSeconds(5), legacyTaskPayload);

        Assert.Equal(FailureCategory.NoChanges, taskFailedEvent.GetPayload<TaskFailed>().Category);
        var taskState = TaskProjection.Fold([taskCreated, taskFailedEvent])!;
        Assert.Equal(FailureCategory.NoChanges, taskState.FailureCategory);
    }

    [Fact]
    public async Task JobScheduler_preserves_underlying_subtask_cause_when_repair_fails_with_needs_human()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(1, new FakeWorkerOptions
        {
            Name = "fake-silent",
            MakeChanges = false,
            FinalMessage = "",
        });
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = ["fake-silent"] });
        var plan = new Plan([new Subtask("main", "Title", "Do it", ["a.txt"], [], "done", "fake-silent")]);

        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.False(result.Succeeded);
        Assert.Equal(JobScheduler.NeedsHuman, result.FailureKind);
        Assert.Equal(FailureCategory.NoChanges, FailureCategoryClassifier.Classify(result.FailureCause ?? result.FailureReason));
    }
}
