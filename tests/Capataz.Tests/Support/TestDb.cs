using Capataz.Core.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Capataz.Tests.Support;

/// <summary>
/// A migrated database for a test. Running every migration costs a few hundred milliseconds and hundreds of tests need one,
/// so it is done once per process and the file copied; a test that wants a database at an older migration migrates itself.
/// </summary>
internal static class TestDb
{
    private static readonly Lazy<string> Template = new(() =>
    {
        var dir = new TempDir("capataz-dbtemplate");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => dir.Dispose();
        var path = Path.Combine(dir.Path, "template.db");
        var options = new DbContextOptionsBuilder<CapatazDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
        using (var db = new CapatazDbContext(options))
            db.Database.Migrate();
        return path;
    });

    /// <summary>Puts the migrated database at <paramref name="path"/> unless there is one; the app's own migration then has nothing to do.</summary>
    public static void Seed(string path)
    {
        if (File.Exists(path) && new FileInfo(path).Length > 0)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.Copy(Template.Value, path, overwrite: true);
    }

    /// <summary>Same as <c>db.Database.MigrateAsync()</c> on a database that does not exist yet.</summary>
    public static async Task MigrateAsync(CapatazDbContext db)
    {
        var connection = db.Database.GetConnectionString();
        var path = connection is null ? null : new SqliteConnectionStringBuilder(connection).DataSource;
        if (string.IsNullOrEmpty(path) || path.StartsWith(':') || (File.Exists(path) && new FileInfo(path).Length > 0))
        {
            await db.Database.MigrateAsync();
            return;
        }
        Seed(path);
    }
}
