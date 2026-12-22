using Capataz.Tests.Support;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Capataz.Core;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Workspaces;
using Capataz.Core.Workers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace Capataz.Tests;

/// <summary>Tests for WorkspaceInstructionsSynthesizer lifecycle.</summary>
public class WorkspaceInstructionsSynthesizerTests
{
    private static async Task<(SqliteWorkspaceStore store, InMemoryDbContextFactory factory, string dbPath)> CreateStoreAsync()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={tempFile}")
            .Options;
        var factory = new InMemoryDbContextFactory(options);
        await using var ctx = new CapatazDbContext(options);
        await ctx.Database.MigrateAsync();
        var store = Build.SqliteWorkspaceStore(factory);
        return (store, factory, tempFile);
    }

    private sealed class FakeOpenRouterClient : IOpenRouterClient
    {
        private readonly Func<string, string?, TimeSpan, CancellationToken, Task<OpenRouterResponse>> _handler;
        public bool IsEnabled => true;
        public string Model => "test-model";

        public FakeOpenRouterClient(Func<string, string?, TimeSpan, CancellationToken, Task<OpenRouterResponse>> handler)
            => _handler = handler;

        public Task<OpenRouterResponse> ChatAsync(string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null,
            Func<string, ValueTask>? onDelta = null)
            => _handler(prompt, jsonSchema, timeout, ct);
    }

    private sealed class FakeOllamaClient : IOllamaClient
    {
        private readonly Func<string, string?, TimeSpan, CancellationToken, Task<OllamaResponse>> _handler;
        public bool IsEnabled => true;
        public string Model => "test-model";

        public FakeOllamaClient(Func<string, string?, TimeSpan, CancellationToken, Task<OllamaResponse>> handler)
            => _handler = handler;

        public Task<OllamaResponse> ChatAsync(string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null, bool? think = null)
            => _handler(prompt, jsonSchema, timeout, ct);
    }

    private static CapatazOptions CreateTestOptions()
    {
        var opts = new CapatazOptions
        {
            Memory = new RepoMemoryOptions
            {
                Enabled = true,
                Providers = ["openrouter"]
            },
            Workspaces = new WorkspaceOptions
            {
                InstructionsRefreshEveryJobs = 5,
                InstructionsRefreshMinHours = 12,
                MaxInstructionsChars = 6000
            }
        };
        return opts;
    }

    [Fact]
    public async Task Refresh_in_suggest_mode_saves_pending_without_overwriting_active_instructions()
    {
        var (store, factory, dbPath) = await CreateStoreAsync();
        try
        {
            var options = Options.Create(CreateTestOptions());
            var time = TimeProvider.System;

            var fakeClient = new FakeOpenRouterClient(async (prompt, schema, timeout, ct) =>
            {
                // Return updated instructions
                return new OpenRouterResponse(
                    Content: """{"updated":true,"instructions":"Updated instructions from AI","reason":"Added new patterns"}""",
                    Tokens: null,
                    DurationMs: 10,
                    Model: "test-model",
                    Error: null,
                    Exhausted: false);
            });

            var synthesizer = Build.WorkspaceInstructionsSynthesizer(
                store, null!, null, options, time, openRouter: fakeClient);

            // Create workspace in suggest mode
            var ws = await store.CreateAsync(new WorkspaceUpsert("Test Project")
            {
                Instructions = "Original instructions",
                InstructionsMode = WorkspaceInstructionsModes.Suggest
            });

            // Refresh
            var result = await synthesizer.RefreshAsync(ws.Workspace.Id, forceApply: false);

            Assert.NotNull(result);
            Assert.True(result.Updated);
            Assert.False(result.Applied); // Should NOT apply in suggest mode
            Assert.Equal("Updated instructions from AI", result.Instructions);
            Assert.Equal("Added new patterns", result.Reason);
            Assert.Equal("openrouter", result.Provider);

            // Verify workspace still has original instructions
            var detail = await store.GetAsync(ws.Workspace.Id);
            Assert.NotNull(detail);
            Assert.Equal("Original instructions", detail.Workspace.Instructions);
            Assert.Equal("Updated instructions from AI", detail.Workspace.PendingInstructions);
            Assert.Equal("Added new patterns", detail.Workspace.PendingInstructionsReason);
        }
        finally
        {
            await store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task Refresh_in_auto_mode_applies_and_keeps_previous_for_revert()
    {
        var (store, factory, dbPath) = await CreateStoreAsync();
        try
        {
            var options = Options.Create(CreateTestOptions());
            var time = TimeProvider.System;

            var fakeClient = new FakeOpenRouterClient(async (prompt, schema, timeout, ct) =>
            {
                return new OpenRouterResponse(
                    Content: """{"updated":true,"instructions":"Auto-applied instructions","reason":"Auto update"}""",
                    Tokens: null,
                    DurationMs: 10,
                    Model: "test-model",
                    Error: null,
                    Exhausted: false);
            });

            var synthesizer = Build.WorkspaceInstructionsSynthesizer(
                store, null!, null, options, time, openRouter: fakeClient);

            // Create workspace in auto mode
            var ws = await store.CreateAsync(new WorkspaceUpsert("Test Project")
            {
                Instructions = "Original instructions",
                InstructionsMode = WorkspaceInstructionsModes.Auto
            });

            // Refresh
            var result = await synthesizer.RefreshAsync(ws.Workspace.Id, forceApply: false);

            Assert.NotNull(result);
            Assert.True(result.Updated);
            Assert.True(result.Applied); // Should apply in auto mode
            Assert.Equal("Auto-applied instructions", result.Instructions);
            Assert.Equal("Auto update", result.Reason);

            // Verify workspace has new instructions and previous is preserved
            var detail = await store.GetAsync(ws.Workspace.Id);
            Assert.NotNull(detail);
            Assert.Equal("Auto-applied instructions", detail.Workspace.Instructions);
            Assert.Equal("Original instructions", detail.Workspace.PreviousInstructions);
            Assert.Null(detail.Workspace.PendingInstructions); // Should be cleared
            Assert.NotNull(detail.Workspace.InstructionsUpdatedAt);
            Assert.Equal(0, detail.Workspace.JobsSinceInstructionsUpdate);
        }
        finally
        {
            await store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task Accept_discard_and_revert_lifecycle_updates_instructions_cleanly()
    {
        var (store, factory, dbPath) = await CreateStoreAsync();
        try
        {
            var options = Options.Create(CreateTestOptions());
            var time = TimeProvider.System;

            // Create workspace with pending instructions
            var ws = await store.CreateAsync(new WorkspaceUpsert("Test Project")
            {
                Instructions = "Original",
                InstructionsMode = WorkspaceInstructionsModes.Suggest
            });

            // Manually set pending (simulating a refresh that saved pending)
            var withPending = await store.SavePendingInstructionsAsync(ws.Workspace.Id, "Pending instructions", "Reason for pending");
            Assert.NotNull(withPending);
            Assert.Equal("Pending instructions", withPending.Workspace.PendingInstructions);
            Assert.Equal("Original", withPending.Workspace.Instructions);

            // Accept pending
            var accepted = await store.AcceptPendingInstructionsAsync(ws.Workspace.Id);
            Assert.NotNull(accepted);
            Assert.Equal("Pending instructions", accepted.Workspace.Instructions);
            Assert.Equal("Original", accepted.Workspace.PreviousInstructions);
            Assert.Null(accepted.Workspace.PendingInstructions);
            Assert.NotNull(accepted.Workspace.InstructionsUpdatedAt);
            Assert.Equal(0, accepted.Workspace.JobsSinceInstructionsUpdate);

            // Now test discard - first set new pending
            await store.SavePendingInstructionsAsync(ws.Workspace.Id, "Another pending", "Another reason");
            var discarded = await store.DiscardPendingInstructionsAsync(ws.Workspace.Id);
            Assert.NotNull(discarded);
            Assert.Equal("Pending instructions", discarded.Workspace.Instructions); // Unchanged
            Assert.Null(discarded.Workspace.PendingInstructions);

            // Test revert
            var reverted = await store.RevertInstructionsAsync(ws.Workspace.Id);
            Assert.NotNull(reverted);
            Assert.Equal("Original", reverted.Workspace.Instructions); // Back to original
            Assert.Equal("Pending instructions", reverted.Workspace.PreviousInstructions); // Swapped
            Assert.NotNull(reverted.Workspace.InstructionsUpdatedAt);

            // Revert again
            var revertedAgain = await store.RevertInstructionsAsync(ws.Workspace.Id);
            Assert.NotNull(revertedAgain);
            Assert.Equal("Pending instructions", revertedAgain.Workspace.Instructions);
            Assert.Equal("Original", revertedAgain.Workspace.PreviousInstructions);
        }
        finally
        {
            await store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task Refresh_with_updated_false_does_not_overwrite_or_set_pending()
    {
        var (store, factory, dbPath) = await CreateStoreAsync();
        try
        {
            var options = Options.Create(CreateTestOptions());
            var time = TimeProvider.System;

            var fakeClient = new FakeOpenRouterClient(async (prompt, schema, timeout, ct) =>
            {
                // Return no update needed
                return new OpenRouterResponse(
                    Content: """{"updated":false,"instructions":null,"reason":"No relevant changes"}""",
                    Tokens: null,
                    DurationMs: 10,
                    Model: "test-model",
                    Error: null,
                    Exhausted: false);
            });

            var synthesizer = Build.WorkspaceInstructionsSynthesizer(
                store, null!, null, options, time, openRouter: fakeClient);

            var ws = await store.CreateAsync(new WorkspaceUpsert("Test Project")
            {
                Instructions = "Original instructions",
                InstructionsMode = WorkspaceInstructionsModes.Suggest
            });

            // Refresh - should return updated=false
            var result = await synthesizer.RefreshAsync(ws.Workspace.Id, forceApply: false);

            Assert.NotNull(result);
            Assert.False(result.Updated);
            Assert.False(result.Applied);
            Assert.Null(result.Instructions);
            Assert.Equal("No relevant changes", result.Reason);

            // Verify workspace unchanged
            var detail = await store.GetAsync(ws.Workspace.Id);
            Assert.NotNull(detail);
            Assert.Equal("Original instructions", detail.Workspace.Instructions);
            Assert.Null(detail.Workspace.PendingInstructions);
            Assert.Null(detail.Workspace.PendingInstructionsReason);
        }
        finally
        {
            await store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task Refresh_puts_the_recent_project_memories_in_the_prompt()
    {
        var (store, factory, dbPath) = await CreateStoreAsync();
        var memory = new SqliteRepoMemoryStore(factory);
        try
        {
            var repoPath = Path.Combine(Path.GetTempPath(), "capataz-synth-repo");
            var created = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            await memory.AddAsync(new RepoMemoryItem(
                ArmStatistics.RepoKey(repoPath), "negative", "Close the pool before deleting the database file",
                ["src/Store.cs"], "job-1", created, created.AddYears(900)), default);

            string? seenPrompt = null;
            var fakeClient = new FakeOpenRouterClient((prompt, schema, timeout, ct) =>
            {
                seenPrompt = prompt;
                return Task.FromResult(new OpenRouterResponse(
                    Content: """{"updated":false,"instructions":null,"reason":"No relevant changes"}""",
                    Tokens: null,
                    DurationMs: 10,
                    Model: "test-model",
                    Error: null,
                    Exhausted: false));
            });

            var synthesizer = Build.WorkspaceInstructionsSynthesizer(
                store, null!, memory, Options.Create(CreateTestOptions()), TimeProvider.System, openRouter: fakeClient);
            var ws = await store.CreateAsync(new WorkspaceUpsert("Test Project") { RepoPath = repoPath });

            await synthesizer.RefreshAsync(ws.Workspace.Id);

            Assert.Contains("Close the pool before deleting the database file", seenPrompt);
        }
        finally
        {
            await memory.DisposeAsync();
            await store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task Refresh_of_a_local_only_repository_sends_nothing_to_a_remote_provider()
    {
        var (store, factory, dbPath) = await CreateStoreAsync();
        var memory = new SqliteRepoMemoryStore(factory);
        try
        {
            var repoPath = Path.Combine(Path.GetTempPath(), "capataz-private-repo");
            var created = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            await memory.AddAsync(new RepoMemoryItem(
                ArmStatistics.RepoKey(repoPath), "negative", "Close the pool before deleting the database file",
                ["src/Store.cs"], "job-1", created, created.AddYears(900)), default);
            var options = CreateTestOptions();
            options.Memory.LocalOnlyRepos = ["capataz-private-repo"];
            var called = false;
            var fakeClient = new FakeOpenRouterClient((prompt, schema, timeout, ct) =>
            {
                called = true;
                return Task.FromResult(new OpenRouterResponse(
                    Content: """{"updated":true,"instructions":"From a remote provider","reason":"x"}""",
                    Tokens: null,
                    DurationMs: 10,
                    Model: "test-model",
                    Error: null,
                    Exhausted: false));
            });

            var synthesizer = Build.WorkspaceInstructionsSynthesizer(
                store, null!, memory, Options.Create(options), TimeProvider.System, openRouter: fakeClient);
            var ws = await store.CreateAsync(new WorkspaceUpsert("Test Project")
            {
                RepoPath = repoPath
            });

            var result = await synthesizer.RefreshAsync(ws.Workspace.Id);

            Assert.False(called);
            Assert.Equal("template", result!.Provider);
        }
        finally
        {
            await memory.DisposeAsync();
            await store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task IncrementCompletedJobsAsync_increments_counter()
    {
        var (store, factory, dbPath) = await CreateStoreAsync();
        try
        {
            var ws = await store.CreateAsync(new WorkspaceUpsert("Test Project"));
            Assert.Equal(0, ws.Workspace.JobsSinceInstructionsUpdate);

            var after1 = await store.IncrementCompletedJobsAsync(ws.Workspace.Id);
            Assert.NotNull(after1);
            Assert.Equal(1, after1.Workspace.JobsSinceInstructionsUpdate);

            var after2 = await store.IncrementCompletedJobsAsync(ws.Workspace.Id);
            Assert.NotNull(after2);
            Assert.Equal(2, after2.Workspace.JobsSinceInstructionsUpdate);
        }
        finally
        {
            await store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task ApplyInstructionsAsync_preserves_previous_and_resets_counter()
    {
        var (store, factory, dbPath) = await CreateStoreAsync();
        try
        {
            var ws = await store.CreateAsync(new WorkspaceUpsert("Test Project")
            {
                Instructions = "Version 1"
            });

            // Apply new instructions
            var applied = await store.ApplyInstructionsAsync(ws.Workspace.Id, "Version 2", "Updated to v2", clearPending: true);
            Assert.NotNull(applied);
            Assert.Equal("Version 2", applied.Workspace.Instructions);
            Assert.Equal("Version 1", applied.Workspace.PreviousInstructions);
            Assert.Equal(0, applied.Workspace.JobsSinceInstructionsUpdate);
            Assert.NotNull(applied.Workspace.InstructionsUpdatedAt);

            // Apply again
            var applied2 = await store.ApplyInstructionsAsync(ws.Workspace.Id, "Version 3", "Updated to v3", clearPending: true);
            Assert.NotNull(applied2);
            Assert.Equal("Version 3", applied2.Workspace.Instructions);
            Assert.Equal("Version 2", applied2.Workspace.PreviousInstructions); // Previous becomes v2
            Assert.Equal(0, applied2.Workspace.JobsSinceInstructionsUpdate);
        }
        finally
        {
            await store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }
}