using Capataz.Core.Orchestration;

namespace Capataz.Tests;

public class ConcurrencyPlannerTests
{
    private const long Gb = 1024L * 1024 * 1024;

    [Fact]
    public void Auto_off_keeps_configured_value()
        => Assert.Equal(4, ConcurrencyPlanner.Decide(4, false, 1 * Gb, 2048, 1536));

    [Fact]
    public void Auto_off_never_goes_below_one()
        => Assert.Equal(1, ConcurrencyPlanner.Decide(0, false, null, 2048, 1536));

    [Fact]
    public void Plenty_of_ram_keeps_configured_value()
        => Assert.Equal(4, ConcurrencyPlanner.Decide(4, true, 16 * Gb, 2048, 1536));

    [Fact]
    public void Tight_ram_reduces_concurrency()
        // 6 GB free - 2 GB reserve = 4096 MB / 1536 = 2
        => Assert.Equal(2, ConcurrencyPlanner.Decide(4, true, 6 * Gb, 2048, 1536));

    [Fact]
    public void Ram_below_reserve_gives_one()
        => Assert.Equal(1, ConcurrencyPlanner.Decide(4, true, 1 * Gb, 2048, 1536));

    [Fact]
    public void Ram_covering_reserve_but_not_two_workers_gives_two()
        // 3 GB free - 2 GB reserve = 1024 MB / 1536 = 0, floor 2
        => Assert.Equal(2, ConcurrencyPlanner.Decide(4, true, 3 * Gb, 2048, 1536));

    [Fact]
    public void Ram_exactly_at_reserve_gives_two()
        => Assert.Equal(2, ConcurrencyPlanner.Decide(4, true, 2 * Gb, 2048, 1536));

    [Fact]
    public void Ram_just_below_reserve_gives_one()
        => Assert.Equal(1, ConcurrencyPlanner.Decide(4, true, 2 * Gb - 1024 * 1024, 2048, 1536));

    [Fact]
    public void Floor_never_exceeds_configured()
    {
        Assert.Equal(1, ConcurrencyPlanner.Decide(1, true, 3 * Gb, 2048, 1536));
        Assert.Equal(1, ConcurrencyPlanner.Decide(1, true, 64 * Gb, 2048, 1536));
    }

    [Fact]
    public void Default_per_worker_mb_is_768()
        => Assert.Equal(768, new Capataz.Core.CapatazOptions().ConcurrencyPerWorkerMb);

    [Fact]
    public void Unknown_ram_keeps_configured_value()
        => Assert.Equal(4, ConcurrencyPlanner.Decide(4, true, null, 2048, 1536));

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    [InlineData(16)]
    public void Running_with_no_active_workers_matches_startup_decision(long freeGb)
        => Assert.Equal(
            ConcurrencyPlanner.Decide(4, true, freeGb * Gb, 2048, 1536),
            ConcurrencyPlanner.DecideRunning(4, true, freeGb * Gb, 2048, 1536, 0));

    [Fact]
    public void Running_does_not_count_active_workers_ram_against_the_limit()
        // 3 GB free + 3 workers * 1536 MB - 2 GB reserve = 5632 MB / 1536 = 3
        => Assert.Equal(3, ConcurrencyPlanner.DecideRunning(4, true, 3 * Gb, 2048, 1536, 3));

    [Fact]
    public void Running_never_exceeds_configured_value()
        => Assert.Equal(4, ConcurrencyPlanner.DecideRunning(4, true, 16 * Gb, 2048, 1536, 4));

    [Fact]
    public void Running_never_goes_below_one()
    {
        Assert.Equal(1, ConcurrencyPlanner.DecideRunning(4, true, 0, 2048, 1536, 0));
        Assert.Equal(1, ConcurrencyPlanner.DecideRunning(0, true, 16 * Gb, 2048, 1536, 0));
    }

    [Fact]
    public void Running_with_auto_off_or_unknown_ram_keeps_configured_value()
    {
        Assert.Equal(4, ConcurrencyPlanner.DecideRunning(4, false, 1 * Gb, 2048, 1536, 2));
        Assert.Equal(4, ConcurrencyPlanner.DecideRunning(4, true, null, 2048, 1536, 2));
    }

    [Fact]
    public void Available_memory_is_positive_on_supported_platforms()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        var bytes = ConcurrencyPlanner.AvailableMemoryBytes();
        Assert.NotNull(bytes);
        Assert.True(bytes > 0);
    }

    [Fact]
    public void Decide_never_goes_above_the_configured_limit()
        => Assert.Equal(3, ConcurrencyPlanner.Decide(3, true, 64L * 1024 * 1024 * 1024, 2048, 768));
}
