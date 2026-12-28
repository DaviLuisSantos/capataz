using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Capataz.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>Workspace defaults, validation, continuation inheritance and memory consolidation for jobs.</summary>
public sealed class WorkspaceJobFlowTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RecordingMemory : IRepoMemoryStore
    {
        public List<RepoMemoryItem> Items { get; } = [];

        public Task AddAsync(RepoMemoryItem item, CancellationToken ct)
        {
            Items.Add(item);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RepoMemoryItem>> RelevantAsync(
            string repoKey, string prompt, IReadOnlyList<string> files, int max, DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RepoMemoryItem>>(Items);
    }

    private sealed class FlowFixture : IAsyncDisposable
    {
        private readonly TempDir _dir = new("capataz-ws-flow");

        public SqliteEventStore Events { get; private set; } = null!;
        public SqliteWorkspaceStore Workspaces { get; private set; } = null!;
        public SqliteThreadMetadataStore Threads { get; private set; } = null!;
        internal JobRequestValidator Validator { get; private set; } = null!;
        internal JobPreparer Preparer { get; private set; } = null!;

        public static async Task<FlowFixture> CreateAsync()
        {
            var fixture = new FlowFixture();
            var paths = new DataPaths(fixture._dir.Path);
            var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
                .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False")
                .Options;
            var factory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
            await using (var db = await factory.CreateDbContextAsync())
                await TestDb.MigrateAsync(db);

            var time = new FixedTime(Now);
            var capatazOptions = Options.Create(new CapatazOptions
            {
                Router = new RouterOptions { Enabled = false, Advisor = "off" },
                Lead = new LeadOptions { AutoSkipPlan = false },
                Duel = new DuelOptions { Enabled = false },
            });

            fixture.Events = new SqliteEventStore(factory, new TaskEventHub(), time);
            fixture.Workspaces = Build.SqliteWorkspaceStore(factory, time);
            fixture.Threads = Build.SqliteThreadMetadataStore(factory, time);

            var worktrees = new WorktreeManager(new GitClient(), Build.Reaper());
            var workers = new WorkerRegistry(
            [
                new FakeWorker(new FakeWorkerOptions { Name = "fake-a", FileName = "a.txt" }),
                new FakeWorker(new FakeWorkerOptions { Name = "fake-b", FileName = "b.txt" }),
            ]);
            var catalog = Build.WorkerCatalog(workers, capatazOptions);
            var selection = new WorkerSelection(workers, catalog, capatazOptions, null!, null!, time);
            var queries = new JobQueries(fixture.Events, worktrees);

            fixture.Validator = new JobRequestValidator(queries, worktrees, capatazOptions, selection, fixture.Workspaces, fixture.Threads);
            fixture.Preparer = new JobPreparer(fixture.Events, worktrees, catalog, capatazOptions, null!, null!, null!, time, null!, selection);
            return fixture;
        }

        public async ValueTask DisposeAsync()
        {
            await Workspaces.DisposeAsync();
            await Threads.DisposeAsync();
            SqliteConnection.ClearAllPools();
            _dir.Dispose();
        }
    }

    [Fact]
    public async Task CreateJob_with_workspace_applies_defaults_and_id()
    {
        await using var fx = await FlowFixture.CreateAsync();
        using var repo = await TempGitRepo.CreateAsync();

        var codeWs = await fx.Workspaces.CreateAsync(new WorkspaceUpsert(
            Name: "Code Project",
            RepoPath: repo.Path,
            DefaultBaseRef: "main",
            DefaultWorker: "fake-a",
            DefaultModel: "model-alpha",
            DefaultMode: WorkspaceModes.Code));

        var codeValidated = await fx.Validator.ValidateAsync(
            new CreateJobRequest(repo.Path, "Add a feature", null, null, null, null, null, WorkspaceId: codeWs.Workspace.Id),
            CancellationToken.None);
        var codeCreated = await fx.Preparer.PrepareAsync(codeValidated, CancellationToken.None);

        Assert.Equal(codeWs.Workspace.Id, codeCreated.WorkspaceId);
        Assert.Equal(["fake-a"], codeCreated.AllowedWorkers);
        Assert.Equal("model-alpha", codeCreated.Decision?.Model);
        Assert.False(codeCreated.Chat);

        var chatWs = await fx.Workspaces.CreateAsync(new WorkspaceUpsert(
            Name: "Chat Project",
            RepoPath: repo.Path,
            DefaultBaseRef: "main",
            DefaultWorker: "fake-b",
            DefaultModel: "model-chat",
            DefaultMode: WorkspaceModes.Chat));

        var chatValidated = await fx.Validator.ValidateAsync(
            new CreateJobRequest(null, "Explain the layout", null, null, null, null, null, WorkspaceId: chatWs.Workspace.Id),
            CancellationToken.None);
        var chatCreated = await fx.Preparer.PrepareAsync(chatValidated, CancellationToken.None);

        Assert.Equal(chatWs.Workspace.Id, chatCreated.WorkspaceId);
        Assert.True(chatCreated.Chat);
        Assert.Equal("main", chatCreated.BaseRef);
        Assert.Equal(["fake-b"], chatCreated.AllowedWorkers);
        Assert.Equal("model-chat", chatCreated.Decision?.Model);
        Assert.Equal(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo.Path)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(chatCreated.RepoPath)),
            ignoreCase: OperatingSystem.IsWindows());
    }

    [Fact]
    public async Task CreateJob_with_unknown_workspace_fails()
    {
        await using var fx = await FlowFixture.CreateAsync();
        using var repo = await TempGitRepo.CreateAsync();

        var ex = await Assert.ThrowsAsync<JobValidationException>(() =>
            fx.Validator.ValidateAsync(
                new CreateJobRequest(repo.Path, "Do work", null, null, ["fake-a"], null, null, WorkspaceId: "ws-missing"),
                CancellationToken.None));

        Assert.True(ex.Errors.ContainsKey("workspaceId"));
        Assert.Contains("ws-missing", ex.Errors["workspaceId"][0]);
    }

    [Fact]
    public async Task Continuation_inherits_workspace_id()
    {
        await using var fx = await FlowFixture.CreateAsync();
        using var repo = await TempGitRepo.CreateAsync();

        var ws1 = await fx.Workspaces.CreateAsync(new WorkspaceUpsert("Workspace One", RepoPath: repo.Path));
        var ws2 = await fx.Workspaces.CreateAsync(new WorkspaceUpsert("Workspace Two", RepoPath: repo.Path));

        const string parentJobId = "job-parent-ws";
        var parentCreated = new JobCreated(
            repo.Path, "Initial question", null, null, ["fake-a"], "HEAD", repo.InitialCommit, false,
            Question: true, WorkspaceId: ws1.Workspace.Id);
        await fx.Events.AppendAsync(parentJobId, JobEventTypes.JobCreated, parentCreated, new EventScope(parentJobId, null));
        await fx.Events.AppendAsync(parentJobId, JobEventTypes.JobCompleted, new JobCompleted(false, [], []), new EventScope(parentJobId, null));

        // Inherits directly from parent job when no thread metadata override exists.
        var firstValidated = await fx.Validator.ValidateAsync(
            new CreateJobRequest(null, "Follow-up one", null, null, ["fake-a"], null, null, ContinuesFrom: parentJobId),
            CancellationToken.None);
        var firstCreated = await fx.Preparer.PrepareAsync(firstValidated, CancellationToken.None);

        Assert.Equal(ws1.Workspace.Id, firstCreated.WorkspaceId);

        // Follows the thread's current workspace after the thread is moved.
        await fx.Threads.EnsureAsync(parentJobId, ws1.Workspace.Id);
        await fx.Threads.PatchAsync(parentJobId, new ThreadMetadataPatch(WorkspaceId: ws2.Workspace.Id));

        var movedValidated = await fx.Validator.ValidateAsync(
            new CreateJobRequest(null, "Follow-up two", null, null, ["fake-a"], null, null, ContinuesFrom: parentJobId),
            CancellationToken.None);
        var movedCreated = await fx.Preparer.PrepareAsync(movedValidated, CancellationToken.None);

        Assert.Equal(ws2.Workspace.Id, movedCreated.WorkspaceId);
    }

    [Fact]
    public async Task RepoMemoryConsolidator_persists_workspace_id()
    {
        using var dir = new TempDir("capataz-ws-mem");
        var paths = new DataPaths(dir.Path);
        var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False")
            .Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);

        var events = new SqliteEventStore(factory, new TaskEventHub(), new FixedTime(Now));
        using var repo = await TempGitRepo.CreateAsync();
        Directory.CreateDirectory(Path.Combine(repo.Path, "src"));
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "src", "Service.cs"), "class Service;\n");
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "add service"]);
        var commit = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();

        const string jobId = "job-mem-ws";
        const string workspaceId = "ws-memory-42";
        var scope = new EventScope(jobId, null);
        await events.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated(repo.Path, "Fix null handling", "dotnet test", null, ["fake-a"], "HEAD", commit, false, WorkspaceId: workspaceId),
            scope);
        await events.AppendAsync(jobId, JobEventTypes.CriticFinished,
            new CriticFinished(new CriticReview(false, "review", [new CriticFinding("blocking", "src/Service.cs", "falta validar nulo no construtor")], "claude", 10)),
            scope);
        await events.AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, ["s1"], ["br-s1"]), scope);

        var memory = new RecordingMemory();
        var consolidator = Build.RepoMemoryConsolidator(
            events,
            memory,
            Options.Create(new CapatazOptions { Memory = new RepoMemoryOptions { Enabled = true, TtlDays = 14 } }),
            new FixedTime(Now));

        await consolidator.ConsolidateAsync(jobId, CancellationToken.None);

        var saved = Assert.Single(memory.Items);
        Assert.Equal(workspaceId, saved.WorkspaceId);
        Assert.Equal("src/Service.cs: falta validar nulo no construtor", saved.Text);
        SqliteConnection.ClearAllPools();
    }
}
