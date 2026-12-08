using Capataz.Core;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class StuckDetectorTests
{
    [Fact]
    public void Triggers_when_same_tool_and_target_repeat_consecutive_times()
    {
        var detector = new StuckDetector(new StuckDetectionOptions { RepeatToolThreshold = 3 });
        var activity = new WorkerActivity(1, "Read", "src/App.cs", null, null);

        Assert.Null(detector.FeedActivity(activity));
        Assert.Null(detector.FeedActivity(activity));
        var reason = detector.FeedActivity(activity);

        Assert.NotNull(reason);
        Assert.Contains("Read", reason);
        Assert.Contains("src/App.cs", reason);
    }

    [Fact]
    public void Non_consecutive_tool_calls_reset_the_counter()
    {
        var detector = new StuckDetector(new StuckDetectionOptions { RepeatToolThreshold = 3 });

        Assert.Null(detector.FeedActivity(new WorkerActivity(1, "Read", "a.cs", null, null)));
        Assert.Null(detector.FeedActivity(new WorkerActivity(2, "Read", "a.cs", null, null)));
        Assert.Null(detector.FeedActivity(new WorkerActivity(3, "Edit", "a.cs", null, null)));
        Assert.Null(detector.FeedActivity(new WorkerActivity(4, "Read", "a.cs", null, null)));
        Assert.Null(detector.FeedActivity(new WorkerActivity(5, "Read", "a.cs", null, null)));
        Assert.Null(detector.TriggeredReason);
    }

    [Fact]
    public void Triggers_on_repeated_identical_error_lines_ignoring_whitespace()
    {
        var detector = new StuckDetector(new StuckDetectionOptions { RepeatOutputThreshold = 3 });

        Assert.Null(detector.FeedLine("error TS2304: Cannot find name Foo"));
        Assert.Null(detector.FeedLine("  error TS2304:   Cannot find name Foo  "));
        var reason = detector.FeedLine("error TS2304: Cannot find name Foo");

        Assert.NotNull(reason);
        Assert.Contains("repeated output/error", reason);
    }

    [Fact]
    public void Disabled_detector_never_triggers()
    {
        var detector = new StuckDetector(new StuckDetectionOptions { Enabled = false, RepeatToolThreshold = 2, RepeatOutputThreshold = 2 });

        for (var i = 0; i < 5; i++)
        {
            Assert.Null(detector.FeedActivity(new WorkerActivity(i, "Bash", "dotnet test", null, null)));
            Assert.Null(detector.FeedLine("identical error line here"));
        }
        Assert.Null(detector.TriggeredReason);
    }
}
