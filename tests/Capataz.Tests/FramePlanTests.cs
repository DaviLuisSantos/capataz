using Capataz.Core.Media;

namespace Capataz.Tests;

public sealed class FramePlanTests
{
    private static readonly Timeline TwoScenes = new(10, 1920, 1080,
        [new TimelineScene("intro", 0, 4), new TimelineScene("demo", 4, 6)]);

    [Fact]
    public void Each_scene_gets_start_middle_and_end()
    {
        var samples = FramePlan.For(TwoScenes, 40);

        Assert.Equal([3, 20, 39], samples.Where(s => s.SceneId == "intro" && s.Reason is "start" or "middle" or "end").Select(s => s.Frame));
        Assert.Equal([43, 70], samples.Where(s => s.SceneId == "demo" && s.Reason is "start" or "middle").Select(s => s.Frame));
        Assert.Equal("first", samples[0].Reason);
        Assert.Equal(0, samples[0].Frame);
        Assert.Equal("last", samples[^1].Reason);
        Assert.Equal(99, samples[^1].Frame);
    }

    [Fact]
    public void Each_cut_gets_a_frame_on_both_sides()
    {
        var cuts = FramePlan.For(TwoScenes, 40).Where(s => s.Reason == "cut").ToList();

        Assert.Equal([38, 42], cuts.Select(s => s.Frame));
        Assert.Equal(["intro", "demo"], cuts.Select(s => s.SceneId));
    }

    [Fact]
    public void Each_frame_says_what_it_is_and_which_ones_are_only_an_entrance()
    {
        var samples = FramePlan.For(TwoScenes, 40).ToDictionary(s => s.Frame);

        Assert.Equal("entrance, 0.2 s after the cut", samples[42].Moment);
        Assert.Equal("entrance, 0.3 s after the start", samples[3].Moment);
        Assert.Equal("leaving, 0.2 s before the cut", samples[38].Moment);
        Assert.Equal("middle of the scene", samples[70].Moment);
        Assert.Equal([0, 3, 42, 43], samples.Values.Where(s => s.IsEntrance).Select(s => s.Frame).Order());
    }

    [Fact]
    public void A_check_that_only_measures_looks_at_each_half_second()
    {
        FrameSample[] samples = [new(0, 0, "a", "first"), new(12, 1.2, "a", "middle"), new(17, 1.7, "b", "start")];

        var denser = FramePlan.Denser(samples);

        Assert.Equal([0, 5, 10, 12, 15, 17], denser.Select(s => s.Frame));
        Assert.Equal(new FrameSample(15, 1.5, "a", "between"), denser[4]);
        Assert.True(FramePlan.Denser([new(0, 0, "a", "first"), new(18000, 600, "a", "last")]).Count <= 161);
    }

    [Fact]
    public void A_long_scene_is_shown_by_more_than_its_middle()
    {
        var samples = FramePlan.For(TwoScenes, 40);

        Assert.Equal([55, 85], samples.Where(s => s.Reason == "shot").Select(s => s.Frame));
        Assert.Equal([20, 55, 70, 85, 99], FramePlan.Sheet(samples, 5).Select(s => s.Frame));
    }

    [Fact]
    public void A_scene_with_no_middle_frame_is_shown_by_one_that_is_not_its_entrance()
    {
        var samples = FramePlan.For(TwoScenes, 40).Where(s => s.Reason is "first" or "start" or "end" or "last").ToList();

        Assert.Equal([39, 99], FramePlan.Sheet(samples, 2).Select(s => s.Frame));
    }

    [Fact]
    public void Over_the_limit_cut_frames_go_first()
    {
        var all = FramePlan.For(TwoScenes, 40);

        var limited = FramePlan.For(TwoScenes, all.Count - 2);

        Assert.Equal(all.Where(s => s.Reason != "cut"), limited);
    }

    [Fact]
    public void A_sheet_with_more_scenes_than_room_covers_the_whole_piece()
    {
        var pages = Enumerable.Range(0, 30).Select(i => new FrameSample(i, 0, $"p{i + 1}", "page")).ToList();

        var frames = FramePlan.Sheet(pages, 9).Select(s => s.Frame).ToList();

        Assert.Equal(9, frames.Count);
        Assert.True(frames[^1] >= 27, string.Join(",", frames));
    }

    [Theory]
    [InlineData(225, 1125, 45)]
    // Seconds stay seconds: a short film, and a long one with a short scene.
    [InlineData(4, 41, 45)]
    [InlineData(8, 692, 700)]
    public void A_timeline_written_in_frames_is_read_as_seconds(double first, double second, double seconds)
    {
        var json = $$"""
            {"fps":30,"width":1920,"height":1080,
             "scenes":[{"id":"a","start":0,"duration":{{first}}},{"id":"b","start":{{first}},"duration":{{second}}}]}
            """;

        Assert.Equal(seconds, TimelineFile.Parse(json).DurationSeconds);
    }

    [Fact]
    public void A_timeline_with_overlapping_scenes_is_rejected()
    {
        const string json = """
            {"fps":30,"width":1920,"height":1080,
             "scenes":[{"id":"a","start":0,"duration":4},{"id":"b","start":3,"duration":2}]}
            """;

        Assert.Throws<InvalidDataException>(() => TimelineFile.Parse(json));
    }
}
