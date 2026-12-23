namespace Capataz.Core.Kinds;

/// <summary>The models of the contract files of a <c>motion</c> job, quoted in the lead rules.</summary>
public static class MotionTemplates
{
    /// <summary><c>DESIGN.md</c>: the design tokens in YAML at the top, then the rationale in prose.</summary>
    public const string Design = """
        ---
        colors: # one entry per role
          background: "#101418"
          surface: "#1B222B"
          text: "#F4F5F7"
          accent: "#FFB020"
        fonts:
          heading: { family: "Inter", weights: [700, 800] }
          body: { family: "Inter", weights: [400, 500] }
        typeScale: # px at 1080p; nothing below 28
          display: 200 # a word or two alone on screen
          title: 112 # the sentence a scene is about
          body: 48
          caption: 32
        wordGap: 0.3em # of the font size of the words
        safeMargin: 6% # of the frame, on every side
        video: { fps: 30, width: 1920, height: 1080 }
        motion:
          enter: { easing: "cubic-bezier(0.16, 1, 0.3, 1)", seconds: 0.6 }
          exit: { easing: "cubic-bezier(0.7, 0, 0.84, 0)", seconds: 0.4 }
        motif: "one wide, soft glow of the accent color at 15% opacity, strongest in the center and fading evenly to nothing with no visible rim, centered behind the text; drawn once by the root composition, it drifts and breathes slowly through the whole video"
        transitions: [cut, crossfade] # the only ones allowed
        ---

        ## Rationale
        Why these colors, typefaces, sizes and movements serve the message, in prose.
        """;

    /// <summary><c>timeline.json</c> with its times: scenes are contiguous from 0, in seconds.</summary>
    public const string Timeline = """
        {
          "fps": 30,
          "width": 1920,
          "height": 1080,
          "scenes": [
            { "id": "intro", "start": 0, "duration": 4 },
            { "id": "offer", "start": 4, "duration": 5 }
          ]
        }
        """;

    /// <summary>A <c>*.motion.json</c> assertions file; <c>bySec</c> counts from the start of the video.</summary>
    public const string SceneAssertions = """
        {
          "assertions": [
            { "kind": "appearsBy", "selector": "#intro-title", "bySec": 1.0 },
            { "kind": "before", "a": "#intro-title", "b": "#intro-subtitle" },
            { "kind": "staysInFrame", "selector": "#intro-title" },
            { "kind": "keepsMoving", "maxStaticSec": 2 }
          ]
        }
        """;
}
