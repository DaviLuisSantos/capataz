using Capataz.Core.Contracts;

namespace Capataz.Tests;

public class RequestFingerprintTests
{
    [Fact]
    public void Second_consecutive_identical_triple_reports_a_repeat()
    {
        var fingerprint = new RequestFingerprint();

        Assert.False(fingerprint.Observe("run", "ok", "s1"));
        Assert.True(fingerprint.Observe("run", "ok", "s1"));
        Assert.True(fingerprint.Observe("run", "ok", "s1"));
    }

    [Fact]
    public void Different_triple_resets_the_count()
    {
        var fingerprint = new RequestFingerprint();

        Assert.False(fingerprint.Observe("run", "ok", "s1"));
        Assert.True(fingerprint.Observe("run", "ok", "s1"));
        Assert.False(fingerprint.Observe("run", "fail", "s1"));
        Assert.True(fingerprint.Observe("run", "fail", "s1"));
        Assert.False(fingerprint.Observe("run", "ok", "s1"));
        Assert.False(fingerprint.Observe("run", "ok", "s2"));
    }

    [Fact]
    public void Any_changed_component_counts_as_a_different_triple()
    {
        var fingerprint = new RequestFingerprint();

        Assert.False(fingerprint.Observe("run", "ok", "s1"));
        Assert.False(fingerprint.Observe("read", "ok", "s1"));
        Assert.False(fingerprint.Observe("read", "ok", "s2"));
        Assert.False(fingerprint.Observe("read", "ok", "s1"));
        Assert.True(fingerprint.Observe("read", "ok", "s1"));
    }

    [Fact]
    public void Component_boundaries_do_not_blur()
    {
        var fingerprint = new RequestFingerprint();

        Assert.False(fingerprint.Observe("a", "b", "c"));
        Assert.False(fingerprint.Observe("a:b", "c", ""));
        Assert.False(fingerprint.Observe("a", "b", "c"));
    }
}
