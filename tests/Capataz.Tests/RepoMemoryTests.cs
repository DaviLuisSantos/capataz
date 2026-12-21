using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Capataz.Tests;

public class RepoMemoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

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
            await TestDb.MigrateAsync(db);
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
            await TestDb.MigrateAsync(db);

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
    public async Task Expired_items_are_not_returned_and_stay_stored()
    {
        using var dir = new TempDir();
        var (factory, _, memory) = await CreateAsync(dir);
        await memory.AddAsync(Item("repo", "negative", "validar entrada do relatorio", ["a.cs"], "j-old", ageDays: 40, ttlDays: 30), default);
        await memory.AddAsync(Item("repo", "negative", "validar parametros do parser", ["a.cs"], "j-new"), default);

        var found = await memory.RelevantAsync("repo", "validar", ["a.cs"], 5, Now, default);

        Assert.Equal(["j-new"], found.Select(i => i.SourceJobId));
        Assert.Equal(2, await CountAsync(factory));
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
}
