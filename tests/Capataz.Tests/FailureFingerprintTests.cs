using Capataz.Core.Verification;

namespace Capataz.Tests;

public class FailureFingerprintTests
{
    private static readonly string[] SixTests = ["  Failed A.One [12 ms]", "  Failed A.Two [3 ms]", "Failed!  - Failed:     6, Passed:   100, Skipped:     0"];

    [Fact]
    public void Extract_normalizes_volatile_paths_and_line_numbers()
    {
        var first = FailureFingerprint.Extract([
            @"2026-12-30T10:00:00Z C:\Users\x\verify\ab12\src\Foo.cs(10,5): error CS0103: The name 'y' does not exist",
            "Build started."]);
        var again = FailureFingerprint.Extract([
            "2026-12-30T11:30:09Z /tmp/verify/ff99/src/Foo.cs(42,1): error CS0103: The name 'y' does not exist"]);

        Assert.Equal(first.DigestHash, again.DigestHash);
        Assert.Equal(12, first.DigestHash.Length);
        Assert.Contains("Foo.cs", Assert.Single(first.Signatures));
        Assert.True(first.IsBuild);
        Assert.NotEqual(first.DigestHash, FailureFingerprint.Extract(["Foo.cs(1,1): error CS0246: missing type"]).DigestHash);
    }

    [Fact]
    public void IsStrictlyBetterThan_returns_true_when_failure_count_drops()
    {
        var six = FailureFingerprint.Extract(SixTests);
        var two = FailureFingerprint.Extract(["  Failed A.Two [9 ms]", "Failed!  - Failed:     2, Passed:   104, Skipped:     0"]);
        var build = FailureFingerprint.Extract(["Foo.cs(1,1): error CS0246: missing type"]);

        Assert.Equal((6, 2), (six.FailureCount, two.FailureCount));
        Assert.True(two.IsStrictlyBetterThan(six));
        Assert.False(six.IsStrictlyBetterThan(two));
        Assert.False(six.IsStrictlyBetterThan(six));
        // It compiles now, although more lines fail.
        Assert.True(six.IsStrictlyBetterThan(build));
        Assert.False(build.IsStrictlyBetterThan(six));
        // An output nothing was read from is not progress.
        Assert.False(FailureFingerprint.Extract(["killed"]).IsStrictlyBetterThan(six));
    }
}
