using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Streaming;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class RepoMemoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static PooledDbContextFactory<CapatazDbContext> NewFactory(TempDir dir)
    {
        var paths = new DataPaths(dir.Path);
        var options = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        return new PooledDbContextFactory<CapatazDbContext>(options);
    }

    private static async Task<(PooledDbContextFactory<CapatazDbContext> Factory, SqliteEventStore Events, SqliteRepoMemoryStore Memory)> CreateAsync(TempDir dir)
    {
        var factory = NewFactory(dir);
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.MigrateAsync();
        return (factory, new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System), new SqliteRepoMemoryStore(factory));
    }

    private static RepoMemoryItem Item(string repo, string polarity, string text, string[] files, string job, int ageDays = 0, int ttlDays = 30) =>
        new(repo, polarity, text, files, job, Now.AddDays(-ageDays), Now.AddDays(-ageDays + ttlDays));

    private static async Task<int> CountAsync(IDbContextFactory<CapatazDbContext> factory)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.RepoMemories.CountAsync();
    }

    // ---- migration -------------------------------------------------------------------------------------------

    [Fact]
    public async Task Migration_creates_the_table_in_a_new_database()
    {
        using var dir = new TempDir();
        var (factory, _, memory) = await CreateAsync(dir);

        await memory.AddAsync(Item("repo", "negative", "x", ["a.cs"], "j1"), default);

        Assert.Equal(1, await CountAsync(factory));
    }

    [Fact]
    public async Task Migration_applies_to_an_existing_database_and_keeps_its_events()
    {
        using var dir = new TempDir();
        var factory = NewFactory(dir);
        await using (var db = await factory.CreateDbContextAsync())
            await db.GetService<IMigrator>().MigrateAsync("20261124175630_AddJobColumns");

        var events = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        await events.AppendAsync("t1", EventTypes.TaskFailed, new TaskFailed("antes"));

        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.MigrateAsync();

        Assert.Single(await events.ReadAsync("t1"));
        await new SqliteRepoMemoryStore(factory).AddAsync(Item("repo", "positive", "x", [], "j1"), default);
        Assert.Equal(1, await CountAsync(factory));
    }

    // ---- store -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Relevance_orders_by_file_overlap_then_prompt_terms_and_skips_the_unrelated()
    {
        using var dir = new TempDir();
        var (_, _, memory) = await CreateAsync(dir);
        await memory.AddAsync(Item("repo", "negative", "validar entrada nula no parser", [], "j-term"), default);
        await memory.AddAsync(Item("repo", "negative", "falha de build", ["src/Orders/Service.cs"], "j-file"), default);
        await memory.AddAsync(Item("repo", "positive", "nada a ver com o pedido", ["docs/readme.md"], "j-none"), default);
        await memory.AddAsync(Item("outro", "negative", "validar entrada nula no parser", ["src/Orders/Service.cs"], "j-other-repo"), default);

        var found = await memory.RelevantAsync(
            "repo", "Corrigir o parser para validar entrada", ["src\\Orders\\Service.cs"], 5, Now, default);

        Assert.Equal(["j-file", "j-term"], found.Select(i => i.SourceJobId));

        var one = await memory.RelevantAsync("repo", "Corrigir o parser para validar entrada", ["src/Orders/Service.cs"], 1, Now, default);
        Assert.Equal(["j-file"], one.Select(i => i.SourceJobId));
    }

    [Fact]
    public async Task Relevance_matches_a_file_the_prompt_mentions_by_name()
    {
        using var dir = new TempDir();
        var (_, _, memory) = await CreateAsync(dir);
        await memory.AddAsync(Item("repo", "negative", "evitar chamada direta", ["src/Billing/Invoice.cs"], "j1"), default);

        var found = await memory.RelevantAsync("repo", "ajustar Invoice.cs para arredondar", [], 5, Now, default);

        Assert.Single(found);
    }

    [Fact]
    public async Task Expired_items_are_not_returned_and_are_swept_on_the_next_add()
    {
        using var dir = new TempDir();
        var (factory, _, memory) = await CreateAsync(dir);
        await memory.AddAsync(Item("repo", "negative", "validar entrada", ["a.cs"], "j-old", ageDays: 40, ttlDays: 30), default);
        await memory.AddAsync(Item("repo", "negative", "validar entrada", ["a.cs"], "j-new"), default);

        var found = await memory.RelevantAsync("repo", "validar", ["a.cs"], 5, Now, default);

        Assert.Equal(["j-new"], found.Select(i => i.SourceJobId));
        // The add of j-new (created at Now) already removed the item that had expired before it.
        Assert.Equal(1, await CountAsync(factory));
    }

    [Fact]
    public async Task Add_is_idempotent_per_source_job_and_polarity()
    {
        using var dir = new TempDir();
        var (factory, _, memory) = await CreateAsync(dir);

        await memory.AddAsync(Item("repo", "negative", "um", ["a.cs"], "j1"), default);
        await memory.AddAsync(Item("repo", "negative", "dois", ["a.cs"], "j1"), default);
        await memory.AddAsync(Item("repo", "positive", "tres", ["a.cs"], "j1"), default);

        Assert.Equal(2, await CountAsync(factory));
    }

    [Fact]
    public void Format_renders_negative_and_positive_lines_and_null_when_empty()
    {
        Assert.Null(RepoMemoryFormat.Render([]));
        var text = RepoMemoryFormat.Render([
            Item("r", "negative", "nao use X", [], "j1"),
            Item("r", "positive", "Y funcionou", [], "j2")]);
        Assert.Equal("- evite: nao use X\n- confirmado: Y funcionou", text);
    }

    // ---- consolidator ----------------------------------------------------------------------------------------

    private static RepoMemoryConsolidator NewConsolidator(SqliteEventStore events, SqliteRepoMemoryStore memory, int ttlDays = 10) =>
        Build.RepoMemoryConsolidator(events, memory, Options.Create(new CapatazOptions { Memory = new RepoMemoryOptions { Enabled = true, TtlDays = ttlDays } }), new FixedTime(Now));

    private static Task Append<T>(SqliteEventStore store, string jobId, string type, T payload, string? subtask = null, string? stream = null) =>
        store.AppendAsync(stream ?? jobId, type, payload, new EventScope(jobId, subtask));

    private static Task Created(SqliteEventStore store, string jobId, string repo) =>
        Append(store, jobId, JobEventTypes.JobCreated,
            new JobCreated(repo, "prompt", null, null, ["cheap"], "HEAD", "abc", false));

    private static async Task SubtaskCommitted(SqliteEventStore store, string jobId, string subtask, params string[] files)
    {
        await Append(store, jobId, JobEventTypes.SubtaskScheduled,
            new SubtaskScheduled(subtask, "task-" + subtask, "cheap", "br-" + subtask, []));
        await Append(store, jobId, EventTypes.ChangesCommitted, new ChangesCommitted("c1", files), subtask, "task-" + subtask);
    }

    private static async Task Repair(SqliteEventStore store, string jobId, string target, string trigger, bool succeeded, string? reason = null, string worker = "cheap")
    {
        await Append(store, jobId, JobEventTypes.RepairStarted, new RepairStarted(target, 1, 1, worker, trigger));
        await Append(store, jobId, JobEventTypes.RepairFinished,
            new RepairFinished(target, 1, 1, succeeded, worker, null, null, 100, reason));
    }

    private static Task Critic(SqliteEventStore store, string jobId, params CriticFinding[] findings) =>
        Append(store, jobId, JobEventTypes.CriticFinished,
            new CriticFinished(new CriticReview(findings.Length == 0, "resumo", findings, "claude", 10)));

    private static Task Completed(SqliteEventStore store, string jobId) =>
        Append(store, jobId, JobEventTypes.JobCompleted, new JobCompleted(false, ["s1"], ["br-s1"]));

    private static async Task<IReadOnlyList<RepoMemoryItem>> AllAsync(SqliteRepoMemoryStore memory, string repoKey, params string[] files) =>
        await memory.RelevantAsync(repoKey, "", files, 20, Now, default);

    [Fact]
    public async Task Consolidate_writes_a_negative_and_a_positive_item_for_a_repaired_job_and_does_not_duplicate()
    {
        using var dir = new TempDir();
        var (factory, events, memory) = await CreateAsync(dir);
        var repoKey = ArmStatistics.RepoKey(dir.Path);
        await Created(events, "j1", dir.Path);
        await SubtaskCommitted(events, "j1", "s1", "src/A.cs", "src/B.cs");
        await Repair(events, "j1", "subtask:s1", "build_failed", succeeded: false, reason: "erro CS1002\nde sintaxe");
        await Repair(events, "j1", "subtask:s1", "build_failed", succeeded: true, worker: "strong");
        await Completed(events, "j1");
        var consolidator = NewConsolidator(events, memory, ttlDays: 10);

        await consolidator.ConsolidateAsync("j1", default);
        await consolidator.ConsolidateAsync("j1", default);

        Assert.Equal(2, await CountAsync(factory));
        var items = await AllAsync(memory, repoKey, "src/A.cs");
        var negative = Assert.Single(items, i => i.Polarity == "negative");
        var positive = Assert.Single(items, i => i.Polarity == "positive");
        Assert.Equal("src/A.cs, src/B.cs: falha build_failed (erro CS1002 de sintaxe)", negative.Text);
        Assert.Equal("src/A.cs, src/B.cs: build_failed corrigido por strong", positive.Text);
        Assert.Equal(["src/A.cs", "src/B.cs"], positive.Files.AsEnumerable());
        Assert.Equal("j1", positive.SourceJobId);
        Assert.Equal(Now.AddDays(10), positive.ExpiresAt);
    }

    [Fact]
    public async Task Consolidate_uses_blocking_critic_findings_for_the_negative_item()
    {
        using var dir = new TempDir();
        var (factory, events, memory) = await CreateAsync(dir);
        var repoKey = ArmStatistics.RepoKey(dir.Path);
        await Created(events, "j1", dir.Path);
        await Critic(events, "j1",
            new CriticFinding("blocking", "src/B.cs", "falta validar nulo"),
            new CriticFinding("minor", "src/C.cs", "nome ruim"));
        await Completed(events, "j1");

        await NewConsolidator(events, memory).ConsolidateAsync("j1", default);

        Assert.Equal(1, await CountAsync(factory));
        var item = Assert.Single(await AllAsync(memory, repoKey, "src/B.cs"));
        Assert.Equal("negative", item.Polarity);
        Assert.Equal("src/B.cs: falta validar nulo", item.Text);
        Assert.Equal(["src/B.cs"], item.Files.AsEnumerable());
    }

    [Fact]
    public async Task Consolidate_writes_only_a_negative_item_when_the_repair_failed()
    {
        using var dir = new TempDir();
        var (factory, events, memory) = await CreateAsync(dir);
        await Created(events, "j1", dir.Path);
        await SubtaskCommitted(events, "j1", "s1", "src/A.cs");
        await Repair(events, "j1", "subtask:s1", "test_failed", succeeded: false, reason: "boom");
        await Append(events, "j1", JobEventTypes.JobFailed, new JobFailed("falhou", []));

        await NewConsolidator(events, memory).ConsolidateAsync("j1", default);

        Assert.Equal(1, await CountAsync(factory));
        var item = Assert.Single(await AllAsync(memory, ArmStatistics.RepoKey(dir.Path), "src/A.cs"));
        Assert.Equal("negative", item.Polarity);
        Assert.Equal("src/A.cs: falha test_failed (boom)", item.Text);
    }

    [Fact]
    public async Task Consolidate_ignores_jobs_without_repair_or_blocking_finding()
    {
        using var dir = new TempDir();
        var (factory, events, memory) = await CreateAsync(dir);
        await Created(events, "plain", dir.Path);
        await Completed(events, "plain");
        await Created(events, "minor", dir.Path);
        await Critic(events, "minor", new CriticFinding("minor", "src/C.cs", "nome ruim"));
        await Completed(events, "minor");
        var consolidator = NewConsolidator(events, memory);

        await consolidator.ConsolidateAsync("plain", default);
        await consolidator.ConsolidateAsync("minor", default);
        await consolidator.ConsolidateAsync("inexistente", default);

        Assert.Equal(0, await CountAsync(factory));
    }

    [Fact]
    public async Task Consolidate_ignores_a_job_that_is_not_terminal()
    {
        using var dir = new TempDir();
        var (factory, events, memory) = await CreateAsync(dir);
        await Created(events, "j1", dir.Path);
        await Repair(events, "j1", "integration", "merge_conflict", succeeded: true);

        await NewConsolidator(events, memory).ConsolidateAsync("j1", default);

        Assert.Equal(0, await CountAsync(factory));
    }
}
