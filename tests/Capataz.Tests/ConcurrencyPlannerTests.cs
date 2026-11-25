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
    public void Unknown_ram_keeps_configured_value()
        => Assert.Equal(4, ConcurrencyPlanner.Decide(4, true, null, 2048, 1536));

    [Fact]
    public void Available_memory_is_positive_on_supported_platforms()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        var bytes = ConcurrencyPlanner.AvailableMemoryBytes();
        Assert.NotNull(bytes);
        Assert.True(bytes > 0);
    }
}
