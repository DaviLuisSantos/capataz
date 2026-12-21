using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Capataz.Tests;

/// <summary>Tests for the AddMemoryV2 migration and the full-text indexes it creates.</summary>
public class MemoryV2MigrationTests
{
    private static DbContextOptions<CapatazDbContext> Options(TempDir dir) =>
        new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={Path.Combine(dir.Path, "memory.db")};Pooling=False").Options;

    private static async Task<List<string>> RefsAsync(CapatazDbContext db, string table, string term)
    {
        var match = SearchText.MatchAny([term]);
        var sql = $"SELECT ref AS Value FROM {table} WHERE {table} MATCH {{0}}";
#pragma warning disable EF1002 // The table name is a constant of the test.
        return await db.Database.SqlQueryRaw<string>(sql, match!).ToListAsync();
#pragma warning restore EF1002
    }

    [Fact]
    public async Task Existing_memories_become_rejected_legacy_with_the_text_intact()
    {
        using var dir = new TempDir();
        await using (var db = new CapatazDbContext(Options(dir)))
        {
            await db.GetService<IMigrator>().MigrateAsync("20261217120000_AddEventReadIndexes");
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO repo_memories (RepoKey, Polarity, Text, FilesJson, SourceJobId, CreatedAt, ExpiresAt) "
                + "VALUES ('repo', 'negative', 'lição antiga', '[]', 'j1', '2026-12-01 00:00:00+00:00', '2027-02-01 00:00:00+00:00')");
        }

        await using (var db = new CapatazDbContext(Options(dir)))
        {
            await db.Database.MigrateAsync();

            Assert.False(db.Database.HasPendingModelChanges());
            var row = await db.RepoMemories.SingleAsync();
            Assert.Equal("lição antiga", row.Text);
            Assert.Equal(MemoryStatuses.Rejected, row.Status);
            Assert.Equal("legacy", row.Origin);
            Assert.Equal(MemoryKinds.Pitfall, row.Kind);
            Assert.Equal(0, row.Helpful);
        }
    }

    [Fact]
    public async Task Indexes_match_without_diacritics_and_by_identifier_fragment()
    {
        using var dir = new TempDir();
        await using var db = new CapatazDbContext(Options(dir));
        await TestDb.MigrateAsync(db);

        await SearchIndexWriter.ReplaceAsync(db, "memory", "1", "texto velho", default);
        await SearchIndexWriter.ReplaceAsync(
            db, "memory", "1", SearchText.Expand("validação no GetUserById"), default);

        Assert.Equal(["1"], await RefsAsync(db, "search_text", "validacao"));
        Assert.Equal(["1"], await RefsAsync(db, "search_text", "user"));
        Assert.Equal(["1"], await RefsAsync(db, "search_trigram", "serbyi"));
        Assert.Empty(await RefsAsync(db, "search_text", "velho"));
        foreach (var odd in new[] { "a\"b", "\"", "*", "OR", "NEAR(x", "body:x" })
        {
            await RefsAsync(db, "search_text", odd);
            await RefsAsync(db, "search_trigram", odd);
        }

        await SearchIndexWriter.RemoveAsync(db, "memory", "1", default);

        Assert.Empty(await RefsAsync(db, "search_text", "validacao"));
        Assert.Empty(await RefsAsync(db, "search_trigram", "serbyi"));
    }
}
