using Capataz.Client;

namespace Capataz.Tests;

/// <summary>Saved window placement against simulated monitors, and the desktop flags that go with it.</summary>
public class WindowPlacementTests
{
    private static readonly ScreenArea Primary = new(0, 0, 1920, 1040);
    private static readonly ScreenArea Left = new(-1280, 0, 1280, 984);

    [Theory]
    [InlineData(100, 80)]     // fully visible
    [InlineData(-1200, 50)]   // on the second monitor
    [InlineData(1700, 500)]   // partly off the right and bottom edges
    [InlineData(-1500, 10)]   // partly off the left edge of the second monitor
    public void Visible_placement_is_kept(int x, int y)
    {
        var placement = new WindowPlacement(x, y, 1000, 700, false, 1);
        Assert.Equal(placement, placement.Fit([Primary, Left]));
    }

    [Theory]
    [InlineData(-1200, 50)]    // monitor on the left is gone
    [InlineData(3000, 200)]    // monitor on the right is gone
    [InlineData(100, -900)]    // monitor above is gone
    [InlineData(100, 2000)]    // monitor below is gone
    [InlineData(int.MaxValue, int.MaxValue)]
    public void Placement_on_a_vanished_monitor_moves_inside_the_primary(int x, int y)
    {
        var fitted = new WindowPlacement(x, y, 1000, 700, false, 1).Fit([Primary]);
        Assert.Equal(new WindowPlacement(460, 170, 1000, 700, false, 1), fitted);
    }

    [Fact]
    public void Size_larger_than_the_screen_is_clamped()
    {
        var fitted = new WindowPlacement(50, 40, 4000, 3000, false, 1).Fit([Primary]);
        Assert.Equal(new WindowPlacement(0, 0, 1920, 1040, false, 1), fitted);
    }

    [Fact]
    public void Size_has_a_minimum()
    {
        var fitted = new WindowPlacement(100, 80, 200, 100, false, 1).Fit([Primary]);
        Assert.Equal(new WindowPlacement(100, 80, 640, 420, false, 1), fitted);
    }

    [Theory]
    [InlineData(0.1, 0.25)]
    [InlineData(9, 4)]
    [InlineData(1.5, 1.5)]
    public void Zoom_is_clamped(double zoom, double expected) =>
        Assert.Equal(expected, new WindowPlacement(100, 80, 1000, 700, false, zoom).Fit([Primary]).Zoom);

    [Fact]
    public void Save_and_load_round_trip()
    {
        var folder = Path.Combine(Path.GetTempPath(), "capataz-test-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder, "window.json");
        try
        {
            var placement = new WindowPlacement(-1200, 50, 1000, 700, true, 1.25);
            placement.Save(path);
            Assert.Equal(placement, WindowPlacement.Load(path));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[1,2]")]
    [InlineData("{\"Width\":\"wide\"}")]
    public void Corrupt_file_loads_as_null(string content)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, content);
            Assert.Null(WindowPlacement.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Missing_file_loads_as_null() =>
        Assert.Null(WindowPlacement.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "window.json")));

    [Fact]
    public void New_flags_default_to_false()
    {
        var o = DesktopOptions.Parse([], _ => null, out var error);
        Assert.Null(error);
        Assert.False(o.DevTools);
        Assert.False(o.NewTask);
        Assert.False(o.FocusNeeds);
    }

    [Fact]
    public void New_flags_are_parsed()
    {
        var devTools = DesktopOptions.Parse(["--devtools"], _ => null, out var e1);
        var newTask = DesktopOptions.Parse(["--new-task"], _ => null, out var e2);
        var focusNeeds = DesktopOptions.Parse(["--focus-needs"], _ => null, out var e3);

        Assert.Null(e1);
        Assert.Null(e2);
        Assert.Null(e3);
        Assert.True(devTools.DevTools);
        Assert.True(newTask.NewTask);
        Assert.True(focusNeeds.FocusNeeds);
    }

    [Fact]
    public void Devtools_can_come_from_the_environment()
    {
        var o = DesktopOptions.Parse([], k => k == "CAPATAZ_DESKTOP_DEVTOOLS" ? "1" : null, out var error);
        Assert.Null(error);
        Assert.True(o.DevTools);
    }
}
