using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Capataz.Core;
using Capataz.Core.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Capataz.Tests;

public sealed class DataBackupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("capataz-data-test-").FullName;
    private readonly Clock _clock = new();
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public void Dispose() => Directory.Delete(_root, true);

    private static CapatazDbContext Context(string root) => new(new DbContextOptionsBuilder<CapatazDbContext>()
        .UseSqlite(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "capataz.db"), Pooling = false }.ToString()).Options);

    private DataBackup Seed(int keep = 7)
    {
        using var db = Context(_root);
        db.Database.Migrate();
        db.Events.Add(new EventRecord
        {
            TaskId = "task", JobId = "job", Seq = 1, Type = "JobCreated", OccurredAt = _clock.Now, Payload = "{}"
        });
        db.SaveChanges();
        Write("chat/file.txt", "conversation");
        Write("artifacts/job/movie.mp4", "video");
        Write("folders/a/objects/01/abc", "history");
        Write("memory-eval.json", "[]");
        return new DataBackup(_root, new BackupOptions { Keep = keep }, _clock);
    }

    private void Write(string name, string contents)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
    }

    [Fact]
    public async Task Restores_events_and_files_while_another_connection_writes()
    {
        var backup = Seed();
        using var stop = new CancellationTokenSource();
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Run(() =>
        {
            try
            {
                using var db = Context(_root);
                var seq = 1;
                do
                {
                    db.Events.Add(new EventRecord
                    {
                        TaskId = "task", JobId = "job", Seq = ++seq, Type = "JobCreated", OccurredAt = _clock.Now, Payload = "{}"
                    });
                    db.SaveChanges();
                    writing.TrySetResult();
                } while (!stop.IsCancellationRequested);
            }
            catch (Exception ex) { writing.TrySetException(ex); throw; }
        });
        BackupResult result;
        try
        {
            await writing.Task;
            result = backup.Create();
        }
        finally
        {
            stop.Cancel();
            await writer;
        }

        var target = Path.Combine(_root, "empty");
        var restore = new DataBackup(target, new BackupOptions(), _clock);
        Assert.NotNull(await restore.RestoreAsync(result.File, _ => true));
        using var restored = Context(target);
        // Every event up to one moment: the copy has no gap.
        var sequence = restored.Events.Where(e => e.JobId == "job").OrderBy(e => e.Id).Select(e => e.Seq).ToList();
        Assert.True(sequence.Count > 1);
        Assert.Equal(Enumerable.Range(1, sequence.Count), sequence);
        Assert.Equal("conversation", File.ReadAllText(Path.Combine(target, "chat/file.txt")));
        Assert.Equal("video", File.ReadAllText(Path.Combine(target, "artifacts/job/movie.mp4")));
        Assert.Equal("history", File.ReadAllText(Path.Combine(target, "folders/a/objects/01/abc")));
        Assert.Equal("[]", File.ReadAllText(Path.Combine(target, "memory-eval.json")));
    }

    [Fact]
    public async Task Altered_bytes_and_traversal_are_rejected_before_confirmation_or_changes()
    {
        var backup = Seed();
        var good = backup.Create().File;
        Write("ui-state.json", "current");
        string[] Snapshot() => Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Order().Select(p => p + Convert.ToBase64String(File.ReadAllBytes(p))).ToArray();
        var initial = Snapshot();
        Assert.Null(await backup.RestoreAsync(good, _ => false));
        Assert.Equal(initial, Snapshot());
        using (var lease = await DataDirectoryLock.TryAcquireAsync(_root, TimeSpan.Zero))
        {
            Assert.NotNull(lease);
            await Assert.ThrowsAsync<InvalidOperationException>(() => backup.RestoreAsync(good, _ => true));
        }
        Assert.Equal(initial, Snapshot());
        foreach (var traversal in new[] { false, true })
        {
            var bad = Path.Combine(_root, "bad.zip");
            File.Copy(good, bad, true);
            using (var zip = ZipFile.Open(bad, ZipArchiveMode.Update))
            {
                if (traversal) zip.CreateEntry("../x");
                else
                {
                    using var entry = zip.GetEntry("chat/file.txt")!.Open();
                    entry.WriteByte((byte)'X');
                }
            }
            var before = Snapshot();
            var confirmed = false;
            await Assert.ThrowsAsync<InvalidDataException>(() => backup.RestoreAsync(bad, _ => confirmed = true));
            Assert.False(confirmed);
            Assert.Equal(before, Snapshot());
            Assert.False(File.Exists(Path.Combine(_root, "x")));
        }
        using (var db = Context(_root))
            db.Database.ExecuteSqlRaw("INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('20990101000000_Future', '99')");
        var future = backup.Create();
        var current = Snapshot();
        await Assert.ThrowsAsync<InvalidDataException>(() => backup.RestoreAsync(future.File, _ => true));
        Assert.Equal(current, Snapshot());
    }

    [Fact]
    public async Task Secrets_never_enter_archives_and_current_values_survive_restore()
    {
        var backup = Seed();
        Write("remote-token", "private-value");
        Write("fleet-token", "private-value");
        Write("workspace-files/a/private.key", "private-value");
        Write("config.json", """
            {"Capataz":{"Port":5317,"Fleet":{"Token":"private-value"},"Telemetry":{"Otlp":{"Headers":"private-value"}}}}
            """);
        Write("chat/busy.txt", "busy");
        BackupResult result;
        using (File.Open(Path.Combine(_root, "chat/busy.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            result = backup.Create();
        Assert.Contains("chat/busy.txt", result.Skipped);
        Assert.Contains("Fleet.Token", result.OmittedSecrets);
        Assert.Contains("Telemetry.Otlp.Headers", result.OmittedSecrets);
        Write("config.json", """{"Capataz":{"Port":6000,"Fleet":{"Token":"current-value"}}}""");
        var safety = await backup.RestoreAsync(result.File, _ => true);
        foreach (var file in new[] { result.File, safety!.File })
        {
            using var zip = ZipFile.OpenRead(file);
            foreach (var entry in zip.Entries)
            {
                using var bytes = new MemoryStream();
                using var input = entry.Open();
                input.CopyTo(bytes);
                var content = Encoding.Latin1.GetString(bytes.ToArray());
                Assert.DoesNotContain("private-value", content);
                Assert.DoesNotContain("current-value", content);
            }
        }
        var config = JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "config.json")))!["Capataz"]!;
        Assert.Equal(5317, config["Port"]!.GetValue<int>());
        Assert.Equal("current-value", config["Fleet"]!["Token"]!.GetValue<string>());
        Assert.Equal("private-value", File.ReadAllText(Path.Combine(_root, "remote-token")));
        Assert.Equal("private-value", File.ReadAllText(Path.Combine(_root, "workspace-files/a/private.key")));
        Assert.Equal("busy", File.ReadAllText(Path.Combine(_root, "chat/busy.txt")));
    }

    [Fact]
    public async Task Retention_only_removes_regular_backups_after_success_and_corruption_keeps_a_raw_safety_copy()
    {
        var backup = Seed(2);
        Write("backups/capataz-before-1.0-20260101000000.db", "migration");
        Write("backups/capataz-before-restore-20260101000000000.zip", "safety");
        var first = backup.CreateIfDue();
        Assert.NotNull(first);
        Assert.Null(backup.CreateIfDue());
        _clock.Now = _clock.Now.AddDays(1);
        var second = backup.Create();
        _clock.Now = _clock.Now.AddDays(1);
        var third = backup.Create();
        Assert.False(File.Exists(first.File));
        Assert.Equal(new[] { third.File, second.File }, backup.List().Select(b => b.File));
        Assert.Equal("migration", File.ReadAllText(Path.Combine(_root, "backups/capataz-before-1.0-20260101000000.db")));
        Assert.Equal("safety", File.ReadAllText(Path.Combine(_root, "backups/capataz-before-restore-20260101000000000.zip")));

        Write("capataz.db", "corrupted");
        var strict = new DataBackup(_root, new BackupOptions { Keep = 1 }, _clock);
        Assert.Throws<InvalidDataException>(() => strict.Create());
        Assert.NotNull(strict.LastAttempt()!.Error);
        Assert.Equal(new[] { third.File, second.File }, strict.List().Select(b => b.File));
        File.SetAttributes(Path.Combine(_root, "folders/a/objects/01/abc"), FileAttributes.ReadOnly);
        var restored = await strict.RestoreAsync(third.File, _ => true);
        Assert.Empty(Directory.GetDirectories(_root, ".*"));
        using var zip = ZipFile.OpenRead(restored!.File);
        using var reader = new StreamReader(zip.GetEntry("capataz.db")!.Open());
        Assert.Equal("corrupted", reader.ReadToEnd());
        using var db = Context(_root);
        Assert.Equal("job", Assert.Single(db.Events).JobId);
    }
}
