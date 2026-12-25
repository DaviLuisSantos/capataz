using Capataz.Core.Git;

namespace Capataz.Tests;

public class CheckoutWatchTests
{
    private static readonly DateTime At = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static CheckoutSnapshot Snapshot(params (string Path, CheckoutFile File)[] files) =>
        new(files.ToDictionary(f => f.Path, f => f.File, StringComparer.Ordinal));

    [Fact]
    public void Only_new_and_edited_dirty_files_count()
    {
        var file = new CheckoutFile(" M", 10, At);
        var before = Snapshot(
            ("resized.txt", file), ("rewritten.txt", file), ("staged.txt", file), ("cleaned.txt", file), ("same.txt", file));
        var after = Snapshot(
            ("resized.txt", file with { Length = 11 }), ("rewritten.txt", file with { WrittenUtc = At.AddSeconds(1) }),
            ("staged.txt", file with { Code = "M " }), ("same.txt", file), ("new.txt", new CheckoutFile("??", 1, At)));

        Assert.Equal(["new.txt", "resized.txt", "rewritten.txt", "staged.txt"], CheckoutWatch.Changed(before, after));
    }
}
