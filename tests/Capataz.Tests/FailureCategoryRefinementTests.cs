using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Tasks;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public sealed class FailureCategoryRefinementTests
{
    [Theory]
    [InlineData("plan rejected: generic reason with no specific cause", FailureCategory.PlanRejected)]
    [InlineData("Plan Rejected: something went wrong", FailureCategory.PlanRejected)]
    [InlineData("PLAN REJECTED: all caps", FailureCategory.PlanRejected)]
    [InlineData("plan rejected: Lead failed (exit 1): unknown error", FailureCategory.PlanRejected)]
    public void Plan_rejected_without_specific_cause_is_plan_rejected(string reason, FailureCategory expected)
    {
        var result = FailureCategoryClassifier.Classify(reason);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("plan rejected: Lead failed (exit 1): You've hit your 5-hour limit", FailureCategory.Quota)]
    [InlineData("plan rejected: Lead failed (exit 1): You've hit your 5-hour limit · resets 3am (America/Sao_Paulo)", FailureCategory.Quota)]
    [InlineData("plan rejected: gemini free quota blocked: gemini free quota cooldown", FailureCategory.Quota)]
    [InlineData("plan rejected: gemini HTTP 429: Your prepayment credits are depleted.", FailureCategory.Credits)]
    [InlineData("plan rejected: gemini HTTP 429: Your prepayment credits are depleted. Please go to AI Studio", FailureCategory.Credits)]
    [InlineData("subtask main failed: worker_denied: Gemini API HTTP 402 (PaymentRequired): Your prepay", FailureCategory.Credits)]
    [InlineData("subtask main failed: worker_denied: Gemini API HTTP 402 (PaymentRequired): { ... Your prepay ...", FailureCategory.Credits)]
    [InlineData("plan rejected: worker_denied: acp worker requested permission outside worktree", FailureCategory.Permission)]
    [InlineData("plan rejected: worker_denied: acp worker requested permission", FailureCategory.Permission)]
    [InlineData("plan rejected: unsafe command", FailureCategory.Permission)]
    [InlineData("plan rejected: permission denied", FailureCategory.Permission)]
    [InlineData("plan rejected: unauthorized command", FailureCategory.Permission)]
    [InlineData("plan rejected: refused to run", FailureCategory.Permission)]
    [InlineData("plan rejected: command not allowed", FailureCategory.Permission)]
    public void Plan_rejected_with_specific_cause_keeps_that_cause(string reason, FailureCategory expected)
    {
        var result = FailureCategoryClassifier.Classify(reason);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("max_steps: worker timed out after 900s with partial changes (7 file(s)); continuing from partial work.", FailureCategory.Timeout)]
    [InlineData("max_steps: worker timed out after 300s", FailureCategory.Timeout)]
    [InlineData("worker timed out after 900s; max_steps exceeded", FailureCategory.Timeout)]
    [InlineData("timed out after 900s; max_steps", FailureCategory.Timeout)]
    [InlineData("process tree killed; max_steps", FailureCategory.Timeout)]
    public void Worker_timeout_wins_over_max_steps(string reason, FailureCategory expected)
    {
        var result = FailureCategoryClassifier.Classify(reason);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("max_steps", FailureCategory.Loop)]
    [InlineData("max_steps: Gemini reached 25 turns", FailureCategory.Loop)]
    [InlineData("worker_denied: max_steps: Gemini reached 25 turns.", FailureCategory.Loop)]
    [InlineData("step limit reached", FailureCategory.Loop)]
    [InlineData("stuck_loop", FailureCategory.Loop)]
    [InlineData("stuck loop", FailureCategory.Loop)]
    [InlineData("repeated tool", FailureCategory.Loop)]
    public void Max_steps_without_timeout_is_loop(string reason, FailureCategory expected)
    {
        var result = FailureCategoryClassifier.Classify(reason);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(FailureCategory.PlanRejected, "plan_rejected")]
    public void Plan_rejected_serializes_as_snake_case(FailureCategory category, string expectedJsonValue)
    {
        var jobJson = JsonSerializer.Serialize(new JobFailed("reason", [], Category: category), CapatazJson.Options);
        using var jobDoc = JsonDocument.Parse(jobJson);
        Assert.Equal(expectedJsonValue, jobDoc.RootElement.GetProperty("category").GetString());

        var taskJson = JsonSerializer.Serialize(new TaskFailed("reason", category), CapatazJson.Options);
        using var taskDoc = JsonDocument.Parse(taskJson);
        Assert.Equal(expectedJsonValue, taskDoc.RootElement.GetProperty("category").GetString());
    }

    [Fact]
    public void Credits_quota_permission_keep_precedence_over_plan_rejected()
    {
        // Credits
        Assert.Equal(FailureCategory.Credits, FailureCategoryClassifier.Classify("plan rejected: Your prepayment credits are depleted"));
        Assert.Equal(FailureCategory.Credits, FailureCategoryClassifier.Classify("plan rejected: HTTP 402: insufficient credits"));

        // Quota
        Assert.Equal(FailureCategory.Quota, FailureCategoryClassifier.Classify("plan rejected: quota reached"));
        Assert.Equal(FailureCategory.Quota, FailureCategoryClassifier.Classify("plan rejected: hit your 5-hour limit"));

        // Permission
        Assert.Equal(FailureCategory.Permission, FailureCategoryClassifier.Classify("plan rejected: worker_denied: acp worker requested permission"));
        Assert.Equal(FailureCategory.Permission, FailureCategoryClassifier.Classify("plan rejected: unsafe command"));
    }
}
