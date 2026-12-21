using Capataz.Core;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Capataz.Tests;

public class MemoryStoreV2Tests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private static async Task<(PooledDbContextFactory<CapatazDbContext> Factory, SqliteRepoMemoryStore Memory)> CreateAsync(TempDir dir)
    {
        var options = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={new DataPaths(dir.Path).DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(options);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
        return (factory, new SqliteRepoMemoryStore(factory));
    }

    private static RepoMemoryItem Item(string polarity, string text, string job, int ageDays = 0, params MemoryCitation[] citations) =>
        new("repo", polarity, text, ["src/Parser.cs"], job, Now.AddDays(-ageDays), Now.AddDays(30 - ageDays),
            Citations: citations);

    private static Task<IReadOnlyList<RepoMemoryItem>> AllAsync(SqliteRepoMemoryStore memory) =>
        memory.ListAsync(new MemoryQuery("repo"), default);

    private static async Task<List<string>> IndexedAsync(IDbContextFactory<CapatazDbContext> factory, string term)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Database
            .SqlQueryRaw<string>("SELECT ref AS Value FROM search_text WHERE source = 'memory' AND search_text MATCH {0}", term)
            .ToListAsync();
    }

    [Fact]
    public async Task A_duplicate_is_merged_into_the_stored_item_and_never_reactivates_a_rejected_one()
    {
        using var dir = new TempDir();
        var (factory, memory) = await CreateAsync(dir);
        const string text = "validar entrada nula antes de chamar GetUserById";
        await memory.AddAsync(Item("negative", text, "j1", 20, new MemoryCitation("src/Parser.cs", Blob: "a1")), default);
        await memory.AddAsync(Item("negative", text + " sempre", "j2", 0,
            new MemoryCitation("src/Parser.cs", Blob: "a2"), new MemoryCitation("src/Lexer.cs")), default);

        var item = Assert.Single(await AllAsync(memory));
        Assert.Equal("j1", item.SourceJobId);
        Assert.Equal(Now.AddDays(30), item.ExpiresAt);
        Assert.Equal(Now, item.LastConfirmedAt);
        Assert.Equal(["src/Parser.cs@a2", "src/Lexer.cs@"], item.Citations!.Select(c => $"{c.Path}@{c.Blob}"));
        Assert.Single(await IndexedAsync(factory, "user"));

        await memory.UpdateAsync(item.Id, new MemoryPatch(Status: MemoryStatuses.Rejected), Now, default);
        await memory.AddAsync(Item("negative", text, "j3"), default);

        Assert.Equal(MemoryStatuses.Rejected, Assert.Single(await AllAsync(memory)).Status);

        Assert.True(await memory.DeleteAsync(item.Id, default));
        Assert.Empty(await IndexedAsync(factory, "user"));
    }

    [Fact]
    public async Task An_opposite_lesson_supersedes_the_stored_one()
    {
        using var dir = new TempDir();
        var (_, memory) = await CreateAsync(dir);
        await memory.AddAsync(Item("negative", "cache do parser quebra testes paralelos", "j1"), default);
        await memory.AddAsync(Item("positive", "cache do parser funciona nos testes paralelos", "j2"), default);

        var items = await AllAsync(memory);
        var old = items.Single(i => i.SourceJobId == "j1");
        var current = items.Single(i => i.SourceJobId == "j2");
        Assert.Equal(MemoryStatuses.Superseded, old.Status);
        Assert.Equal(current.Id, old.SupersededBy);

        var found = await memory.RelevantAsync("repo", "parser", [], 5, Now, default);
        Assert.Equal(["j2"], found.Select(i => i.SourceJobId));
        var recent = await memory.RecentAsync("repo", 5, Now, null, WorkspaceMemoryModes.Inherit, default);
        Assert.Equal(["j2"], recent.Select(i => i.SourceJobId));
    }

    [Fact]
    public async Task A_candidate_supersedes_its_opposite_only_when_approved()
    {
        using var dir = new TempDir();
        var (_, memory) = await CreateAsync(dir);
        await memory.AddAsync(Item("negative", "cache do parser quebra testes paralelos", "j1"), default);
        await memory.AddAsync(Item("positive", "cache do parser funciona nos testes paralelos", "j2")
            with { Status = MemoryStatuses.Candidate }, default);

        var items = await AllAsync(memory);
        Assert.Equal(MemoryStatuses.Active, items.Single(i => i.SourceJobId == "j1").Status);
        var candidate = items.Single(i => i.SourceJobId == "j2");

        await memory.UpdateAsync(candidate.Id, new MemoryPatch(Status: MemoryStatuses.Active), Now, default);

        var old = (await AllAsync(memory)).Single(i => i.SourceJobId == "j1");
        Assert.Equal((MemoryStatuses.Superseded, candidate.Id), (old.Status, old.SupersededBy));
    }

    [Fact]
    public async Task Rejecting_the_job_that_superseded_an_item_brings_it_back()
    {
        using var dir = new TempDir();
        var (_, memory) = await CreateAsync(dir);
        await memory.AddAsync(Item("negative", "cache do parser quebra testes paralelos", "j1"), default);
        await memory.AddAsync(Item("positive", "cache do parser funciona nos testes paralelos", "j2"), default);

        Assert.Equal(1, await memory.RejectBySourceJobAsync("j2", default));

        var old = (await AllAsync(memory)).Single(i => i.SourceJobId == "j1");
        Assert.Equal(MemoryStatuses.Active, old.Status);
        Assert.Null(old.SupersededBy);
    }

    [Fact]
    public async Task A_useful_vote_renews_the_original_term_and_two_wrong_ones_reject()
    {
        using var dir = new TempDir();
        var (_, memory) = await CreateAsync(dir);
        await memory.AddAsync(Item("negative", "validar entrada", "j1", ageDays: 20), default);
        var id = Assert.Single(await AllAsync(memory)).Id;

        await memory.FeedbackAsync(id, true, Now, default);
        await memory.FeedbackAsync(id, true, Now.AddDays(10), default);
        await memory.FeedbackAsync(id, false, Now.AddDays(10), default);

        var item = (await memory.GetAsync(id, default))!;
        Assert.Equal((2, 1, MemoryStatuses.Active), (item.Helpful, item.Harmful, item.Status));
        Assert.Equal(Now.AddDays(40), item.ExpiresAt);

        await memory.FeedbackAsync(id, false, Now.AddDays(10), default);

        Assert.Equal(MemoryStatuses.Rejected, (await memory.GetAsync(id, default))!.Status);
    }

    [Fact]
    public async Task Rejecting_by_source_job_takes_its_items_out_of_use()
    {
        using var dir = new TempDir();
        var (_, memory) = await CreateAsync(dir);
        await memory.AddAsync(Item("negative", "validar entrada do relatorio", "j1"), default);
        await memory.AddAsync(Item("negative", "registrar falhas do parser", "j2"), default);

        Assert.Equal(1, await memory.RejectBySourceJobAsync("j1", default));

        var found = await memory.RelevantAsync("repo", "", ["src/Parser.cs"], 5, Now, default);
        Assert.Equal(["j2"], found.Select(i => i.SourceJobId));
    }

    [Fact]
    public async Task A_prompt_that_only_names_the_repository_finds_nothing()
    {
        using var dir = new TempDir();
        var (_, memory) = await CreateAsync(dir);
        await memory.AddAsync(new RepoMemoryItem("d:/projetos/capataz", "negative", "o capataz precisa do banco migrado",
            [], "j1", Now, Now.AddDays(30)), default);

        Assert.Empty(await memory.RelevantAsync("d:/projetos/capataz", "melhorar o Capataz", [], 5, Now, default));
    }
}
