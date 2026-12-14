using System;
using Capataz.Core.Jobs;
using Xunit;

namespace Capataz.Tests;

/// <summary>Tests for ProjectContext injection in LeadPrompt and SubtaskPrompt.</summary>
public class WorkspacePromptTests
{
    [Fact]
    public void LeadPrompt_without_project_context_is_unchanged()
    {
        var request = new LeadRequest(
            RepoPath: "/repo",
            Prompt: "test prompt",
            AllowedWorkers: ["fake"],
            BuildCommand: null,
            PreviousError: null,
            Model: null,
            RepoMap: "repo map",
            PriorFailure: null,
            Signals: null,
            ReproTest: false,
            OnLine: null,
            Memory: null,
            OutOfTurns: false,
            Explorer: null,
            ProtectedPaths: null,
            SingleShot: false,
            WebResearch: null,
            ExecutesPlan: false,
            SimpleWorkers: null,
            Effort: null,
            ProjectContext: null);

        var prompt = LeadPrompt.Build(request);

        Assert.Contains("Job-specific constraints:", prompt);
        Assert.Contains("Repository map (files at the base commit)", prompt);
        Assert.Contains("repo map", prompt);
        Assert.DoesNotContain("## Project context", prompt);
    }

    [Fact]
    public void LeadPrompt_places_project_context_inside_stable_prefix_before_dynamic_header()
    {
        var request = new LeadRequest(
            RepoPath: "/repo",
            Prompt: "test prompt",
            AllowedWorkers: ["fake"],
            BuildCommand: null,
            PreviousError: null,
            Model: null,
            RepoMap: "repo map",
            PriorFailure: null,
            Signals: null,
            ReproTest: false,
            OnLine: null,
            Memory: null,
            OutOfTurns: false,
            Explorer: null,
            ProtectedPaths: null,
            SingleShot: false,
            WebResearch: null,
            ExecutesPlan: false,
            SimpleWorkers: null,
            Effort: null,
            ProjectContext: "## Project instructions\nFollow these rules.\n\n## Project knowledge\n- Note: test\n- file.txt: content");

        var prompt = LeadPrompt.Build(request);

        // Project context should be after repo map and before dynamic header
        var repoMapIdx = prompt.IndexOf("repo map", StringComparison.Ordinal);
        var projectCtxIdx = prompt.IndexOf("## Project instructions", StringComparison.Ordinal);
        var dynamicHeaderIdx = prompt.IndexOf("Job-specific constraints:", StringComparison.Ordinal);

        Assert.True(repoMapIdx >= 0, "Repo map should be present");
        Assert.True(projectCtxIdx > repoMapIdx, "Project context should be after repo map");
        Assert.True(dynamicHeaderIdx > projectCtxIdx, "Dynamic header should be after project context");
    }

    [Fact]
    public void SubtaskPrompt_includes_project_context_for_change_and_question_modes()
    {
        var request = new SubtaskRunRequest(
            JobId: "job-1",
            Subtask: new Subtask("sub-1", "Title", "Description", ["file1.cs"], [], "Accept", "worker"),
            RepoPath: "/repo",
            JobPrompt: "Overall job prompt",
            BaseRef: "main",
            BaseCommit: "abc123",
            Branch: "branch",
            MergeBranches: [],
            BuildCommand: null,
            TimeoutSeconds: 300,
            Question: false,
            RepoMap: "repo map",
            Model: null,
            Effort: null,
            Context: "conversation",
            Route: null,
            WholeJob: false,
            ReproTest: false,
            Memory: null,
            Handoff: null,
            DependencyReports: null,
            ProjectContext: "## Project instructions\nFollow these rules.\n\n## Project knowledge\n- Note: test");

        var prompt = SubtaskPrompt.Build(request);

        Assert.Contains("## Project instructions", prompt);
        Assert.Contains("Follow these rules", prompt);
        Assert.Contains("## Project knowledge", prompt);
        Assert.Contains("- Note: test", prompt);

        // Should be before conversation
        var projectCtxIdx = prompt.IndexOf("## Project instructions", StringComparison.Ordinal);
        var conversationIdx = prompt.IndexOf("## Earlier conversation", StringComparison.Ordinal);
        Assert.True(projectCtxIdx < conversationIdx, "Project context should be before conversation");

        // Question mode
        var questionRequest = request with { Question = true };
        var questionPrompt = SubtaskPrompt.Build(questionRequest);

        Assert.Contains("## Project instructions", questionPrompt);
        Assert.Contains("Follow these rules", questionPrompt);

        var projectCtxIdx2 = questionPrompt.IndexOf("## Project instructions", StringComparison.Ordinal);
        var repoMapIdx = questionPrompt.IndexOf("repo map", StringComparison.Ordinal);
        var conversationIdx2 = questionPrompt.IndexOf("## Earlier conversation", StringComparison.Ordinal);
        Assert.True(projectCtxIdx2 > repoMapIdx, "Project context should be after repo map in question mode");
        Assert.True(conversationIdx2 > projectCtxIdx2, "Conversation should be after project context in question mode");
    }
}