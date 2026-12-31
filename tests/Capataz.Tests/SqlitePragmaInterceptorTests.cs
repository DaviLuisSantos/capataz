using Capataz.Core.Persistence;
using Capataz.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capataz.Tests;

public class SqlitePragmaInterceptorTests
{
    [Fact]
    public async Task ConnectionOpened_applies_busy_timeout_synchronous_and_foreign_keys()
    {
        using var dir = new TempDir("capataz-pragmas");
        var options = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={Path.Combine(dir.Path, "a.db")};Pooling=False").AddInterceptors(new SqlitePragmaInterceptor()).Options;
        await using var db = new CapatazDbContext(options);
        await db.Database.OpenConnectionAsync();
        var connection = (SqliteConnection)db.Database.GetDbConnection();

        Assert.Equal((10000L, 2L, 1L), (Scalar(connection, "PRAGMA busy_timeout"), Scalar(connection, "PRAGMA synchronous"),
            Scalar(connection, "PRAGMA foreign_keys")));
    }

    [Fact]
    public async Task QuickCheck_rebuilds_corrupted_fts5_only_when_restricted_to_search_tables()
    {
        using var dir = new TempDir("capataz-fts");
        var path = Path.Combine(dir.Path, "capataz.db");
        TestDb.Seed(path);
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        Assert.False(await DatabaseHealth.EnsureAsync(connection, path, dir.Path, NullLogger.Instance));

        Run(connection, "INSERT INTO search_text (source, ref, body) VALUES ('job', '1', 'resilient worker')");
        // The index no longer has what the content has.
        Run(connection, "DELETE FROM search_text_data WHERE id > 10");

        Assert.True(await DatabaseHealth.EnsureAsync(connection, path, dir.Path, NullLogger.Instance));
        Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM search_text WHERE search_text MATCH 'resilient'"));
        Assert.Single(Directory.GetDirectories(Path.Combine(dir.Path, DatabaseBackup.Folder), "damaged-*"));
        Assert.InRange(Assert.Single(DatabaseHealth.Rebuilds(dir.Path)), DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow);
    }

    [Fact]
    public void Damage_outside_the_search_tables_is_not_rebuilt()
    {
        Assert.True(DatabaseHealth.OnlySearch(["malformed inverted index for FTS5 table main.search_text"]));
        Assert.False(DatabaseHealth.OnlySearch(["malformed inverted index for FTS5 table main.search_text", "row 3 missing from index ix_events"]));
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static void Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}

public class VirtualizedDataGuardTests
{
    private const string Real = @"C:\Users\u\AppData\Local\Capataz";
    private const string Cache = @"C:\Users\u\AppData\Local\Packages\App_1\LocalCache\Local\Capataz";

    [Fact]
    public void Guard_refuses_when_database_and_wal_resolve_to_different_roots()
    {
        Assert.Equal(Cache + @"\capataz.db", VirtualizedDataGuard.Redirected(Real, [Cache + @"\capataz.db", Real + @"\capataz.db-wal"]));
        Assert.Null(VirtualizedDataGuard.Redirected(Real, [Real + @"\capataz.db", Real + @"\capataz.db-wal"]));
        // A whole data directory inside the package is consistent.
        Assert.Null(VirtualizedDataGuard.Redirected(Cache, [Cache + @"\capataz.db"]));
    }
}
