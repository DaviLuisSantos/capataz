using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class RepoMemoryConsolidatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>Keeps what the consolidator stores, so these tests do not depend on the rules of the store.</summary>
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

    private static async Task<SqliteEventStore> EventsAsync(TempDir dir)
    {
        var paths = new DataPaths(dir.Path);
        var options = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(options);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
        return new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
    }

    private static async Task<(TempGitRepo Repo, string Commit)> RepoAsync()
    {
        var repo = await TempGitRepo.CreateAsync();
        Directory.CreateDirectory(Path.Combine(repo.Path, "src"));
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "src", "A.cs"), "class A;\n");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "src", "B.cs"), "class B;\n");
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "files"]);
        return (repo, (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim());
    }

    private static RepoMemoryConsolidator NewConsolidator(SqliteEventStore events, IRepoMemoryStore memory, int ttlDays = 10) =>
        Build.RepoMemoryConsolidator(events, memory, Options.Create(new CapatazOptions { Memory = new RepoMemoryOptions { Enabled = true, TtlDays = ttlDays } }), new FixedTime(Now));

    private static Task Append<T>(SqliteEventStore store, string jobId, string type, T payload, string? subtask = null, string? stream = null) =>
        store.AppendAsync(stream ?? jobId, type, payload, new EventScope(jobId, subtask));

    private static Task Created(SqliteEventStore store, string jobId, string repo, string commit, string prompt = "prompt", string? issues = null) =>
        Append(store, jobId, JobEventTypes.JobCreated,
            new JobCreated(repo, prompt, "dotnet test", null, ["cheap"], "HEAD", commit, false, Issues: issues));

    private static async Task SubtaskCommitted(SqliteEventStore store, string jobId, string subtask, string commit, params string[] files)
    {
        await Append(store, jobId, JobEventTypes.SubtaskScheduled,
            new SubtaskScheduled(subtask, "task-" + subtask, "cheap", "br-" + subtask, []));
        await Append(store, jobId, EventTypes.ChangesCommitted, new ChangesCommitted(commit, files), subtask, "task-" + subtask);
    }

    private static async Task Repair(SqliteEventStore store, string jobId, string target, string trigger, bool succeeded)
    {
        await Append(store, jobId, JobEventTypes.RepairStarted, new RepairStarted(target, 1, 1, "cheap", trigger));
        await Append(store, jobId, JobEventTypes.RepairFinished,
            new RepairFinished(target, 1, 1, succeeded, "cheap", null, null, 100, null));
    }

    private static Task Verified(SqliteEventStore store, string jobId) =>
        Append(store, jobId, JobEventTypes.JobVerifyFinished, new JobVerifyFinished(true, 0, false, []));

    private static Task Critic(SqliteEventStore store, string jobId, params CriticFinding[] findings) =>
        Append(store, jobId, JobEventTypes.CriticFinished,
            new CriticFinished(new CriticReview(findings.Length == 0, "resumo", findings, "claude", 10)));

    private static Task Completed(SqliteEventStore store, string jobId) =>
        Append(store, jobId, JobEventTypes.JobCompleted, new JobCompleted(false, ["s1"], ["br-s1"]));

    private static async Task<List<MemoryConsolidated>> ConsolidatedAsync(SqliteEventStore store, string jobId) =>
        [.. (await store.ReadJobAsync(jobId, 0)).Where(e => e.Type == JobEventTypes.MemoryConsolidated)
            .Select(e => e.GetPayload<MemoryConsolidated>())];

    [Fact]
    public async Task A_finding_of_a_repaired_and_verified_job_is_active_with_its_blob_and_is_consolidated_once()
    {
        using var dir = new TempDir();
        var events = await EventsAsync(dir);
        var (repo, commit) = await RepoAsync();
        using var owned = repo;
        await Created(events, "j1", repo.Path, commit);
        await SubtaskCommitted(events, "j1", "s1", commit, "src/A.cs");
        await Critic(events, "j1",
            new CriticFinding("blocking", "src/B.cs", "falta validar nulo"),
            new CriticFinding("minor", "src/A.cs", "nome ruim"));
        await Repair(events, "j1", "subtask:s1", "build_failed", succeeded: true);
        await Verified(events, "j1");
        await Completed(events, "j1");
        var memory = new RecordingMemory();
        var consolidator = NewConsolidator(events, memory);

        await consolidator.ConsolidateAsync("j1", default);
        await consolidator.ConsolidateAsync("j1", default);

        // Without a synthesis there is no "fixed by <worker>" lesson, only the finding.
        var item = Assert.Single(memory.Items);
        Assert.Equal("negative", item.Polarity);
        Assert.Equal("src/B.cs: falta validar nulo", item.Text);
        Assert.Equal(["src/B.cs"], item.Files.AsEnumerable());
        Assert.NotNull(Assert.Single(item.Citations!).Blob);
        Assert.Equal((MemoryStatuses.Active, MemoryKinds.Pitfall, "critic"), (item.Status, item.Kind, item.Origin));
        Assert.Equal(Now.AddDays(10), item.ExpiresAt);
        Assert.Equal(1, Assert.Single(await ConsolidatedAsync(events, "j1")).Added);
    }

    [Fact]
    public async Task A_repair_taken_off_the_branch_proves_nothing()
    {
        using var dir = new TempDir();
        var events = await EventsAsync(dir);
        var (repo, commit) = await RepoAsync();
        using var owned = repo;
        await Created(events, "j1", repo.Path, commit);
        await SubtaskCommitted(events, "j1", "s1", commit, "src/A.cs");
        await Repair(events, "j1", "integration", "visual_feedback", succeeded: true);
        await Append(events, "j1", JobEventTypes.RepairUndone, new RepairUndone(commit, 1));
        await Verified(events, "j1");
        await Critic(events, "j1", new CriticFinding("blocking", "src/B.cs", "falta validar nulo"));
        await Completed(events, "j1");
        var memory = new RecordingMemory();

        await NewConsolidator(events, memory).ConsolidateAsync("j1", default);

        Assert.Equal(MemoryStatuses.Candidate, Assert.Single(memory.Items).Status);
    }

    [Fact]
    public async Task Findings_without_proof_stay_candidates_and_the_refused_ones_say_why()
    {
        using var dir = new TempDir();
        var events = await EventsAsync(dir);
        var (repo, commit) = await RepoAsync();
        using var owned = repo;
        await Created(events, "j1", repo.Path, commit);
        await Critic(events, "j1",
            new CriticFinding("blocking", "src/Nope.cs", "arquivo que não existe"),
            new CriticFinding("blocking", "src/A.cs", "não mexer no servidor"),
            new CriticFinding("blocking", "src/B.cs:12", "falta validar nulo"));
        await Completed(events, "j1");
        // Proven by the tests, but the request brought the text of an issue.
        await Created(events, "j2", repo.Path, commit, issues: "## Cited GitHub issues");
        await Critic(events, "j2", new CriticFinding("blocking", "src/A.cs", "falta fechar o arquivo"));
        await Repair(events, "j2", "integration", "test_failed", succeeded: true);
        await Verified(events, "j2");
        await Completed(events, "j2");
        var memory = new RecordingMemory();
        var consolidator = NewConsolidator(events, memory);

        await consolidator.ConsolidateAsync("j1", default);
        await consolidator.ConsolidateAsync("j2", default);

        Assert.Equal(["src/B.cs: falta validar nulo", "src/A.cs: falta fechar o arquivo"], memory.Items.Select(i => i.Text));
        Assert.All(memory.Items, i => Assert.Equal(MemoryStatuses.Candidate, i.Status));
        Assert.Equal(
            [MemoryGate.NoCitation, MemoryGate.RequestScope],
            Assert.Single(await ConsolidatedAsync(events, "j1")).Rejected.AsEnumerable());
    }

    [Fact]
    public async Task Only_a_terminal_job_is_consolidated_even_when_it_taught_nothing()
    {
        using var dir = new TempDir();
        var events = await EventsAsync(dir);
        await Created(events, "plain", dir.Path, "abc");
        await Completed(events, "plain");
        await Created(events, "running", dir.Path, "abc");
        await Repair(events, "running", "integration", "merge_conflict", succeeded: true);
        var memory = new RecordingMemory();
        var consolidator = NewConsolidator(events, memory);

        await consolidator.ConsolidateAsync("plain", default);
        await consolidator.ConsolidateAsync("running", default);
        await consolidator.ConsolidateAsync("inexistente", default);

        Assert.Empty(memory.Items);
        Assert.Equal(0, Assert.Single(await ConsolidatedAsync(events, "plain")).Added);
        Assert.Empty(await ConsolidatedAsync(events, "running"));
    }
}
