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
    public void Edits_of_one_file_with_different_text_are_progress_not_a_loop()
    {
        var detector = new StuckDetector(new StuckDetectionOptions { RepeatToolThreshold = 4 });

        for (var i = 0; i < 8; i++)
            Assert.Null(detector.FeedActivity(new WorkerActivity(i, "Edit", "src/DesktopOptions.cs", null, null, $"edit-{i}")));
        Assert.Null(detector.TriggeredReason);
    }

    [Fact]
    public void The_same_edit_repeated_is_still_a_loop()
    {
        var detector = new StuckDetector(new StuckDetectionOptions { RepeatToolThreshold = 4 });
        var edit = new WorkerActivity(1, "Edit", "src/DesktopOptions.cs", null, null, "same");

        for (var i = 0; i < 3; i++)
            Assert.Null(detector.FeedActivity(edit));
        Assert.NotNull(detector.FeedActivity(edit));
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
    public void Strict_alternation_between_two_calls_triggers_ping_pong_when_window_fills()
    {
        var detector = new StuckDetector(new StuckDetectionOptions { PingPongWindow = 6 });
        var read = new WorkerActivity(1, "Read", "a.cs", null, null);
        var edit = new WorkerActivity(2, "Edit", "b.cs", null, null);

        for (var i = 0; i < 5; i++)
            Assert.Null(detector.FeedActivity(i % 2 == 0 ? read : edit));
        var reason = detector.FeedActivity(edit);

        Assert.Equal("ping-pong: Read 'a.cs' <-> Edit 'b.cs'", reason);
        Assert.Equal(reason, detector.TriggeredReason);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Stops_on_the_third_complete_cycle(int period)
    {
        var detector = new StuckDetector();
        for (var i = 0; i < 60; i++)
        {
            var reason = detector.FeedActivity(new WorkerActivity(i, "Read", $"page-{i % period}", null, null));
            if (i < period * 3 - 1)
                Assert.Null(reason);
            else
            {
                Assert.NotNull(reason);
                return;
            }
        }
        Assert.Fail("Replayed all 60 calls of the stalled pilot.");
    }

    [Fact]
    public void Zero_ping_pong_window_disables_detection()
    {
        var detector = new StuckDetector(new StuckDetectionOptions { PingPongWindow = 0 });

        for (var i = 0; i < 12; i++)
            Assert.Null(detector.FeedActivity(new WorkerActivity(i, i % 2 == 0 ? "Read" : "Edit", "a.cs", null, null)));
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

    private sealed class MovingTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Touch_restarts_the_idle_count()
    {
        var time = new MovingTime();
        var detector = new StuckDetector(new StuckDetectionOptions { MaxIdleSeconds = 60 }, time);

        time.Now += TimeSpan.FromSeconds(100);
        detector.Touch();
        Assert.Null(detector.CheckIdle());

        time.Now += TimeSpan.FromSeconds(61);
        Assert.NotNull(detector.CheckIdle());
    }

    [Fact]
    public void The_silence_is_noticed_before_it_reaches_the_default_limit()
    {
        var time = new MovingTime();
        var start = time.Now;
        var limit = new StuckDetectionOptions().MaxIdleSeconds;
        var detector = new StuckDetector(new StuckDetectionOptions(), time);

        time.Now = start.AddSeconds(StuckDetector.SilentNoticeSeconds - 1);
        Assert.Null(detector.SilentSince);
        time.Now = start.AddSeconds(limit - 1);
        Assert.Equal(start, detector.SilentSince);
        Assert.Null(detector.CheckIdle());

        time.Now = start.AddSeconds(limit);
        Assert.Equal(StuckDetector.SilentReason(limit), detector.CheckIdle());
        Assert.True(StuckDetector.IsSilence(detector.TriggeredReason));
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
