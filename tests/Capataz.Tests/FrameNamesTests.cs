using Capataz.Core.Media;

namespace Capataz.Tests;

public sealed class FrameNamesTests
{
    private static readonly FrameSample[] Samples =
        [new(0, 0, "intro", "first"), new(9, 0.3, "intro", "start"), new(45, 1.5, "intro", "middle")];

    [Fact]
    public void A_file_named_with_its_frame_number_gets_that_sample()
    {
        var map = FrameNames.Map(["frames/element-045.jpeg", "frames/element-009.jpeg"], Samples);

        Assert.Equal(Samples[2], map["frames/element-045.jpeg"]);
        Assert.Equal(Samples[1], map["frames/element-009.jpeg"]);
    }

    [Fact]
    public void Files_without_frame_numbers_are_matched_in_order_only_when_the_count_agrees()
    {
        // Two numbers per name: an index and a time, neither of them the frame.
        string[] names = ["frame-2-at-1.5s.png", "frame-0-at-0.0s.png", "frame-1-at-0.3s.png"];

        var map = FrameNames.Map([.. names, "contact-sheet.jpg"], Samples);

        Assert.Equal([0, 9, 45], new[] { names[1], names[2], names[0] }.Select(n => map[n].Frame));
        Assert.Equal(3, map.Count);
        Assert.Empty(FrameNames.Map(names[..2], Samples));
    }
}
