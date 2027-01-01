using Capataz.Tests.Support;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Capataz.Server;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace Capataz.Tests;

/// <summary>Tests for ThreadTitleGenerator, WorkspaceInstructionsService, and ThreadTitleService.</summary>
public class ThreadTitleAndBackgroundTests
{
    private static async Task<(SqliteWorkspaceStore store, InMemoryDbContextFactory factory, string dbPath, IEventStore eventStore)> CreateTestSetupAsync()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={tempFile}")
            .Options;
        var factory = new InMemoryDbContextFactory(options);
        await using var ctx = new CapatazDbContext(options);
        await ctx.Database.MigrateAsync();
        var store = Build.SqliteWorkspaceStore(factory);
        var eventStore = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        return (store, factory, tempFile, eventStore);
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

    private sealed class FakeThreadMetadataStore : IThreadMetadataStore
    {
        private readonly ConcurrentDictionary<string, ThreadMetadata> _threads = new();

        public Task<IReadOnlyList<ThreadMetadata>> ListAsync(string? workspaceId = null, bool includeArchived = false, CancellationToken ct = default)
        {
            var list = _threads.Values
                .Where(t => workspaceId == null || t.WorkspaceId == workspaceId)
                .Where(t => includeArchived || !t.Archived)
                .ToList();
            return Task.FromResult<IReadOnlyList<ThreadMetadata>>(list);
        }

        public Task<ThreadMetadata?> GetAsync(string rootJobId, CancellationToken ct = default)
        {
            _threads.TryGetValue(rootJobId, out var meta);
            return Task.FromResult(meta);
        }

        public Task<ThreadMetadata> EnsureAsync(string rootJobId, string? workspaceId = null, string? summaryCheckpoint = null, CancellationToken ct = default)
        {
            var meta = _threads.GetOrAdd(rootJobId, new ThreadMetadata(
                rootJobId, workspaceId, null, false, false, null, null,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            return Task.FromResult(meta);
        }

        public Task<ThreadMetadata> PatchAsync(string rootJobId, ThreadMetadataPatch patch, CancellationToken ct = default)
        {
            var meta = _threads.GetOrAdd(rootJobId, new ThreadMetadata(
                rootJobId, null, null, false, false, null, null,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

            var updated = meta with
            {
                WorkspaceId = patch.WorkspaceId ?? meta.WorkspaceId,
                Title = patch.Title ?? (patch.ClearTitle ? null : meta.Title),
                Pinned = patch.Pinned ?? meta.Pinned,
                Archived = patch.Archived ?? meta.Archived,
                SummaryCheckpoint = patch.SummaryCheckpoint ?? meta.SummaryCheckpoint,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            _threads[rootJobId] = updated;
            return Task.FromResult(updated);
        }

        public Task<bool> DeleteAsync(string rootJobId, CancellationToken ct = default)
        {
            return Task.FromResult(_threads.TryRemove(rootJobId, out _));
        }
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
                InstructionsRefreshEveryJobs = 2,
                InstructionsRefreshMinHours = 12,
                MaxInstructionsChars = 6000,
                AutoTitleEnabled = true
            }
        };
        return opts;
    }

    [Fact]
    public async Task ThreadTitleGenerator_falls_back_cleanly_when_llm_unavailable()
    {
        var options = Options.Create(CreateTestOptions());
        var generator = Build.ThreadTitleGenerator(options, openRouter: null, ollama: null);

        // Short prompt - should use fallback
        var title1 = await generator.GenerateAsync("Fix a bug in the login flow");
        Assert.NotNull(title1);
        Assert.Equal("Fix a bug in the login flow", title1);

        // Long prompt without sentence ending - should truncate first line
        var longPrompt = "This is a very long prompt without a clear sentence ending that goes on and on and should be truncated at 60 characters";
        var title2 = await generator.GenerateAsync(longPrompt);
        Assert.NotNull(title2);
        Assert.True(title2.Length <= 60);
        Assert.StartsWith("This is a very long prompt without a clear sentence ending", title2);

        // Prompt with sentence ending
        var title3 = await generator.GenerateAsync("Create a new user authentication module. This will handle login and logout.");
        Assert.NotNull(title3);
        Assert.Equal("Create a new user authentication module.", title3);
    }

    [Fact]
    public async Task ThreadTitleGenerator_uses_llm_when_available()
    {
        var options = Options.Create(CreateTestOptions());

        var fakeClient = new FakeOpenRouterClient(async (prompt, schema, timeout, ct) =>
        {
            return new OpenRouterResponse(
                Content: """{"title":"Create user auth module"}""",
                Tokens: null,
                DurationMs: 10,
                Model: "test-model",
                Error: null,
                Exhausted: false);
        });

        var generator = Build.ThreadTitleGenerator(options, openRouter: fakeClient);

        var title = await generator.GenerateAsync("Create a comprehensive user authentication module with JWT tokens and refresh logic");
        Assert.NotNull(title);
        Assert.Equal("Create user auth module", title);
    }

    [Fact]
    public async Task ThreadTitleService_sets_title_for_new_root_job_and_preserves_existing_title()
    {
        var (store, factory, dbPath, eventStore) = await CreateTestSetupAsync();
        try
        {
            var options = Options.Create(CreateTestOptions());
            var hub = new TaskEventHub();
            var threadStore = new FakeThreadMetadataStore();
            var generator = Build.ThreadTitleGenerator(options, openRouter: null, ollama: null);
            var logger = new Microsoft.Extensions.Logging.Abstractions.NullLogger<ThreadTitleService>();

            var service = new ThreadTitleService(hub, threadStore, eventStore, generator, options, logger);

            // Simulate a JobCreated event for a root job
            var jobId = Guid.CreateVersion7().ToString("N");
            var jobCreated = new JobCreated(
                RepoPath: "/test/repo",
                Prompt: "Create a new user authentication module with JWT tokens",
                TestCommand: null,
                BuildCommand: null,
                AllowedWorkers: [],
                BaseRef: "main",
                BaseCommit: "abc123",
                PlanOnly: false,
                ContinuesFrom: null, // Root job
                WorkspaceId: "ws-1"
            );

            var streamEvent = StreamEvent.FromDurable(new TaskEvent(
                Id: 1,
                TaskId: jobId,
                Seq: 1,
                Type: JobEventTypes.JobCreated,
                OccurredAt: DateTimeOffset.UtcNow,
                Payload: JsonElement.Parse(System.Text.Json.JsonSerializer.Serialize(jobCreated, CapatazJson.Options)),
                JobId: jobId
            ));

            // Handle JobCreated event directly
            await service.HandleAsync(streamEvent, default);

            // Verify title was set
            var thread = await threadStore.GetAsync(jobId);
            Assert.NotNull(thread);
            Assert.NotNull(thread.Title);
            Assert.True(thread.Title.Length <= 60);
            Assert.Contains("authentication", thread.Title, StringComparison.OrdinalIgnoreCase);

            // Now test that existing title is preserved for the same jobId
            var existingTitle = "My Custom Title";
            await threadStore.PatchAsync(jobId, new ThreadMetadataPatch(Title: existingTitle));

            await service.HandleAsync(streamEvent, default);

            var threadPreserved = await threadStore.GetAsync(jobId);
            Assert.NotNull(threadPreserved);
            Assert.Equal(existingTitle, threadPreserved.Title);
        }
        finally
        {
            await store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task InstructionsService_triggers_refresh_only_after_threshold_and_respects_manual_mode()
    {
        var (store, factory, dbPath, eventStore) = await CreateTestSetupAsync();
        try
        {
            var options = Options.Create(CreateTestOptions());
            var hub = new TaskEventHub();
            var logger = new Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkspaceInstructionsService>();

            // Create workspace in suggest mode
            var ws = await store.CreateAsync(new WorkspaceUpsert("Test Project")
            {
                Instructions = "Original instructions",
                InstructionsMode = WorkspaceInstructionsModes.Suggest
            });

            // Track synthesizer calls
            var synthesizerCalls = new ConcurrentQueue<string>();

            var fakeClient = new FakeOpenRouterClient(async (prompt, schema, timeout, ct) =>
            {
                synthesizerCalls.Enqueue("called");
                return new OpenRouterResponse(
                    Content: """{"updated":true,"instructions":"Refreshed instructions","reason":"Auto refresh"}""",
                    Tokens: null,
                    DurationMs: 10,
                    Model: "test-model",
                    Error: null,
                    Exhausted: false);
            });

            var synthesizer = Build.WorkspaceInstructionsSynthesizer(
                store, eventStore, null, options, TimeProvider.System, openRouter: fakeClient);

            var service = new WorkspaceInstructionsService(
                hub, eventStore, store, synthesizer, TimeProvider.System, options, logger);

            var jobId = Guid.CreateVersion7().ToString("N");
            var wsId = ws.Workspace.Id;

            // First job completion - should not trigger (threshold is 2)
            var jobCreated1 = new JobCreated(
                RepoPath: "/test/repo",
                Prompt: "First job",
                TestCommand: null,
                BuildCommand: null,
                AllowedWorkers: [],
                BaseRef: "main",
                BaseCommit: "abc123",
                PlanOnly: false,
                ContinuesFrom: null,
                WorkspaceId: wsId
            );

            var scope1 = new EventScope(jobId, null);
            await eventStore.AppendAsync(jobId, JobEventTypes.JobCreated, jobCreated1, scope1);
            var completed1 = StreamEvent.FromDurable(
                await eventStore.AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(true, [], null), scope1));

            await service.HandleAsync(completed1, default);

            // Should not have triggered refresh yet
            Assert.Equal(0, synthesizerCalls.Count);

            // Second job completion - should trigger (threshold reached)
            var jobId2 = Guid.CreateVersion7().ToString("N");
            var jobCreated2 = new JobCreated(
                RepoPath: "/test/repo",
                Prompt: "Second job",
                TestCommand: null,
                BuildCommand: null,
                AllowedWorkers: [],
                BaseRef: "main",
                BaseCommit: "abc123",
                PlanOnly: false,
                ContinuesFrom: null,
                WorkspaceId: wsId
            );

            var scope2 = new EventScope(jobId2, null);
            await eventStore.AppendAsync(jobId2, JobEventTypes.JobCreated, jobCreated2, scope2);
            var completed2 = StreamEvent.FromDurable(
                await eventStore.AppendAsync(jobId2, JobEventTypes.JobCompleted, new JobCompleted(true, [], null), scope2));

            await service.HandleAsync(completed2, default);

            // Should have triggered refresh now
            Assert.Equal(1, synthesizerCalls.Count);

            // Verify pending instructions were saved (suggest mode)
            var detail = await store.GetAsync(wsId);
            Assert.NotNull(detail);
            Assert.Equal("Refreshed instructions", detail.Workspace.PendingInstructions);
            Assert.Equal("Original instructions", detail.Workspace.Instructions); // Unchanged

            // Now test manual mode - should never trigger
            var wsManual = await store.CreateAsync(new WorkspaceUpsert("Manual Project")
            {
                Instructions = "Manual instructions",
                InstructionsMode = WorkspaceInstructionsModes.Manual
            });

            var jobId3 = Guid.CreateVersion7().ToString("N");
            var jobCreated3 = new JobCreated(
                RepoPath: "/test/repo",
                Prompt: "Manual mode job",
                TestCommand: null,
                BuildCommand: null,
                AllowedWorkers: [],
                BaseRef: "main",
                BaseCommit: "abc123",
                PlanOnly: false,
                ContinuesFrom: null,
                WorkspaceId: wsManual.Workspace.Id
            );

            var scope3 = new EventScope(jobId3, null);
            await eventStore.AppendAsync(jobId3, JobEventTypes.JobCreated, jobCreated3, scope3);
            var completed3 = StreamEvent.FromDurable(
                await eventStore.AppendAsync(jobId3, JobEventTypes.JobCompleted, new JobCompleted(true, [], null), scope3));

            await service.HandleAsync(completed3, default);

            // Should NOT have triggered for manual mode
            Assert.Equal(1, synthesizerCalls.Count);
        }
        finally
        {
            await store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }
}