using Capataz.Core.Budget;

namespace Capataz.Tests;

public class QuotaCheckpointTests
{
    [Fact]
    public void Load_missing_returns_null()
    {
        var path = Path.Combine(Path.GetTempPath(), "capataz-quota-checkpoint-" + Guid.NewGuid().ToString("N"), "missing.json");

        var loaded = QuotaCheckpoint.Load(path);

        Assert.Null(loaded);
    }

    [Fact]
    public void Save_then_Load_roundtrips()
    {
        var dir = Path.Combine(Path.GetTempPath(), "capataz-quota-checkpoint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "checkpoint.json");
        try
        {
            var resumeAt = new DateTimeOffset(2026, 12, 27, 10, 30, 0, TimeSpan.Zero);
            var checkpoint = new QuotaCheckpoint("step-1", "diff --git a/a b/a", "dotnet test --filter A", resumeAt);

            checkpoint.Save(path);
            var loaded = QuotaCheckpoint.Load(path);

            Assert.NotNull(loaded);
            Assert.Equal(checkpoint.Step, loaded.Step);
            Assert.Equal(checkpoint.Diff, loaded.Diff);
            Assert.Equal(checkpoint.PendingTest, loaded.PendingTest);
            Assert.Equal(checkpoint.ResumeAt, loaded.ResumeAt);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Save_replaces_existing_atomically_and_Load_allows_null_resume()
    {
        var dir = Path.Combine(Path.GetTempPath(), "capataz-quota-checkpoint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "checkpoint.json");
        try
        {
            new QuotaCheckpoint("old", "old-diff", "old-test", DateTimeOffset.UtcNow).Save(path);
            var updated = new QuotaCheckpoint("new", "new-diff", "new-test", null);

            updated.Save(path);
            var loaded = QuotaCheckpoint.Load(path);

            Assert.NotNull(loaded);
            Assert.Equal("new", loaded.Step);
            Assert.Equal("new-diff", loaded.Diff);
            Assert.Equal("new-test", loaded.PendingTest);
            Assert.Null(loaded.ResumeAt);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
