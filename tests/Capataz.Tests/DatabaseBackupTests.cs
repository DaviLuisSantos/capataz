using Capataz.Core.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Capataz.Tests;

public class DatabaseBackupTests
{
    [Fact]
    public async Task Backs_up_only_with_pending_migration_keeps_three_and_finds_newest()
    {
        var dir = Path.Combine(Path.GetTempPath(), "capataz-backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var dbPath = Path.Combine(dir, "capataz.db");
            await using var db = new CapatazDbContext(
                new DbContextOptionsBuilder<CapatazDbContext>().UseSqlite($"Data Source={dbPath}").Options);

            // No file yet: nothing to back up.
            Assert.Null(await DatabaseBackup.BackupIfPendingAsync(db, dbPath, dir, "1.0.0"));

            // Existing database with all migrations pending: backed up.
            await using (var create = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
            {
                await create.OpenAsync();
                var cmd = create.CreateCommand();
                cmd.CommandText = "CREATE TABLE t(x)";
                await cmd.ExecuteNonQueryAsync();
            }
            Assert.NotNull(await DatabaseBackup.BackupIfPendingAsync(db, dbPath, dir, "1.0.0"));

            // Fully migrated: no backup.
            await db.Database.MigrateAsync();
            Assert.Null(await DatabaseBackup.BackupIfPendingAsync(db, dbPath, dir, "1.0.0"));

            // Retention and lookup, with fixed names.
            var folder = Path.Combine(dir, DatabaseBackup.Folder);
            foreach (var stamp in new[] { "20260101000001", "20260101000002", "20260101000003", "20260101000004" })
                File.WriteAllText(Path.Combine(folder, $"capataz-before-0.9.0-{stamp}.db"), "x");
            DatabaseBackup.Prune(folder);
            Assert.Equal(DatabaseBackup.Keep, Directory.GetFiles(folder).Length);
            Assert.EndsWith("capataz-before-0.9.0-20260101000004.db", DatabaseBackup.FindBefore(dir, "0.9.0"));
            Assert.Null(DatabaseBackup.FindBefore(dir, "2.0.0"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
