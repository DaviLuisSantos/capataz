using System;
using System.Collections.Generic;
using Capataz.Core.Api;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Xunit;

namespace Capataz.Tests;

/// <summary>Tests for WorkspaceId propagation in Job models, Events, and Cache.</summary>
public class WorkspaceJobProjectionTests
{
    [Fact]
    public void Fold_preserves_workspace_id_from_accepted_and_created_events()
    {
        var jobId = Guid.CreateVersion7().ToString("N");
        var workspaceId = "ws-123";

        var created = new JobCreated(
            "/repo", "test prompt", null, null, ["fake"], "main", "abc123", false,
            WorkspaceId: workspaceId);
        var request = new CreateJobRequest(
            RepoPath: "/repo", Prompt: "test prompt", TestCommand: null, BuildCommand: null,
            AllowedWorkers: ["fake"], BaseRef: "main", PlanOnly: false,
            ForceClaude: false, SkipPlan: false, EscalateOnFailure: false,
            ContinuesFrom: null, Question: false, Model: null, Effort: null,
            Review: false, Race: null, ReproTest: false, Scout: false,
            Deferrable: false, Paired: null, WorkspaceId: workspaceId);
        var accepted = new JobAccepted(request);

        var events = new List<TaskEvent>
        {
            new(1, jobId, 1, JobEventTypes.JobCreated, DateTimeOffset.UtcNow,
                System.Text.Json.JsonSerializer.SerializeToElement(created),
                jobId, null),
            new(2, jobId, 2, JobEventTypes.JobAccepted, DateTimeOffset.UtcNow,
                System.Text.Json.JsonSerializer.SerializeToElement(accepted),
                jobId, null),
        };

        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);

        Assert.NotNull(state);
        Assert.Equal(workspaceId, state.WorkspaceId);
    }

    [Fact]
    public void Fold_handles_legacy_job_created_json_without_workspace_id()
    {
        var jobId = Guid.CreateVersion7().ToString("N");

        // Legacy event without WorkspaceId
        var legacyCreated = new
        {
            RepoPath = "/repo",
            Prompt = "test prompt",
            TestCommand = (string?)null,
            BuildCommand = (string?)null,
            AllowedWorkers = new[] { "fake" },
            BaseRef = "main",
            BaseCommit = "abc123",
            PlanOnly = false,
            ForceClaude = false,
            SkipPlan = false,
            EscalateOnFailure = false,
            EscalatedFrom = (string?)null,
            PriorFailure = (string?)null,
            ContinuesFrom = (string?)null,
            Question = false,
            Decision = (object?)null,
            ContextCut = false,
            Behind = (object?)null,
            Issues = (string?)null,
            Advice = (object?)null,
            GitSync = (string?)null,
            Review = false,
            Race = (int?)null,
            PromptTokens = (int?)null,
            ReproTest = false,
            Scout = false,
            Paired = (object?)null,
            Duel = false,
            ExplorerTrial = (object?)null,
            ExecutesPlan = false
            // No WorkspaceId field
        };

        var events = new List<TaskEvent>
        {
            new(1, jobId, 1, JobEventTypes.JobCreated, DateTimeOffset.UtcNow,
                System.Text.Json.JsonSerializer.SerializeToElement(legacyCreated),
                jobId, null),
        };

        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);

        Assert.NotNull(state);
        Assert.Null(state.WorkspaceId); // Should be null for legacy events
    }

    [Fact]
    public void ToSummary_maps_workspace_id()
    {
        var state = new JobState
        {
            Id = Guid.CreateVersion7().ToString("N"),
            Status = JobStatus.Completed,
            RepoPath = "/repo",
            Prompt = "test",
            WorkspaceId = "ws-456",
            IsTerminal = true,
            AllowedWorkers = ["fake"],
            BaseRef = "main",
            BaseCommit = "abc123",
            EstimatedCostUsd = 0m,
            DurationMs = 1000,
            CreatedAt = DateTimeOffset.UtcNow,
            Tokens = new TokenUsage(0, 0, 0, 0, 0, 0, 0),
        };

        var summary = Capataz.Server.JobSummaryCache.ToSummary(state);

        Assert.Equal("ws-456", summary.WorkspaceId);
    }
}