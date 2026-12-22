using Capataz.Core.Media;

namespace Capataz.Tests;

public sealed class NarrationTimelineTests
{
    private const string Draft = """
        {"fps":10,"width":1920,"height":1080,"composition":"Main",
         "scenes":[{"id":"intro","anchors":["s1","s2"],"title":"Olá"},{"id":"demo","anchors":["s3"]}]}
        """;

    private const string Script = """
        # Narração
        [s1] Olá, mundo!

        [s2] É simples.
        [s3] Veja agora.
        """;

    private const string Words = """
        {"segments":[{"words":[
          {"word":" Ola","start":0.2,"end":0.5},{"word":" mundo.","start":0.5,"end":1.0},
          {"word":" E","start":1.2,"end":1.3},{"word":" simples","start":1.3,"end":1.9}]},
         {"words":[{"word":" veja","start":2.34,"end":2.7},{"word":" agora","start":2.7,"end":3.26}]}]}
        """;

    private static Timeline Bind(string words = Words) => NarrationTimeline.Bind(
        TimelineFile.ParseDraft(Draft)!, NarrationTimeline.ParseScript(Script), NarrationTimeline.ParseWords(words));

    [Fact]
    public void Scene_times_come_from_the_measured_words()
    {
        var scenes = Bind().Scenes;

        Assert.Equal((0.0, 2.3), (scenes[0].Start, scenes[0].Duration));
        Assert.Equal((2.3, 1.0), (scenes[1].Start, scenes[1].Duration));
    }

    [Fact]
    public void A_sentence_missing_from_the_audio_is_an_error_that_names_it()
    {
        const string words = """
            [{"text":"Olá","start":0,"end":0.4},{"text":"mundo","start":0.4,"end":1},
             {"text":"veja","start":1,"end":1.5},{"text":"agora","start":1.5,"end":2}]
            """;

        var error = Assert.Throws<InvalidDataException>(() => Bind(words));

        Assert.Contains("É simples.", error.Message);
    }

    [Fact]
    public void Scenes_are_contiguous_after_rounding_to_frames()
    {
        var bound = Bind();

        var first = bound.Scenes[0];
        Assert.Equal(first.Start + first.Duration, bound.Scenes[1].Start, 9);
        Assert.All(bound.Scenes, s => Assert.Equal(Math.Round(s.Duration * bound.Fps), s.Duration * bound.Fps, 9));
    }

    [Fact]
    public void A_draft_timeline_has_anchors_and_no_times()
    {
        var draft = TimelineFile.ParseDraft(Draft);

        Assert.Equal(["s1", "s2"], draft!.Scenes[0].Anchors!);
        Assert.Equal(0, draft.Scenes[0].Duration);
        Assert.Null(TimelineFile.ParseDraft(NarrationTimeline.Write(Draft, Bind())));
    }

    [Fact]
    public void The_bound_timeline_parses_as_a_final_one()
    {
        var json = NarrationTimeline.Write(Draft, Bind());

        var timeline = TimelineFile.Parse(json);

        Assert.Equal(3.3, timeline.DurationSeconds, 9);
        Assert.Equal(["s3"], timeline.Scenes[1].Anchors!);
        Assert.Contains("\"composition\": \"Main\"", json);
        Assert.Contains("\"title\": \"Olá\"", json);
    }
}
