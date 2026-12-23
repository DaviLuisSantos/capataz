using Capataz.Core.Artifacts;
using Capataz.Core.Contracts;

namespace Capataz.Core.Kinds;

/// <summary>The built-in <c>motion</c> kind. Its checks depend on the engine: see <see cref="KindStageSource"/>.</summary>
internal static class MotionKind
{
    public static KindDefinition Definition { get; } = new(JobKinds.Motion, LeadRules, WorkerRules,
        ["DESIGN.md", "timeline.json", "**/*.motion.json", "narration/**"],
        [
            new("out/**/*.mp4", ArtifactRoles.Final),
            new("out/**/*.webm", ArtifactRoles.Final),
            new("out/.capataz/frames/**", ArtifactRoles.Preview),
        ],
        [], Rubric, RequiresContract: true);

    private const string LeadRules = """
        This is a video made with code. Plan it contract first; where these rules differ from the general ones above, these win.
        - The first subtask is the contract, with no dependsOn. Only it lists contract files in "files": DESIGN.md, timeline.json, **/*.motion.json and narration/**.
        - Then one subtask per scene, each owning exactly one file.
        - No scene defines a color, font, margin or duration outside the contract.
        - The message of a scene is large: a word alone uses "display", a sentence uses "title" (smaller only when it does not fit two lines). "body" and "caption" are for what supports it.
        - The contract has one motif: a quiet shape behind the text, the same in every scene, that keeps moving from the first to the last frame.
        - The acceptance of each scene names the assertions of the contract that the scene has to meet.
        - In a Remotion project, the root composition has the id in "composition" of timeline.json, or "Main" when it has none.
        - The assembly (root composition, transitions) is the last subtask and depends on every scene.
        - Never return an atomic plan.
        - The assertions are one file next to the root composition, named after it (index.motion.json for index.html), covering every scene; its selectors start with the scene id (#intro-title) and name elements inside the scene, never the root of the scene. keepsMoving appears once, without withinSelector: with a selector it counts the whole film, so a scene that starts later always fails.
        - With narration, the contract also writes narration/script.md, one sentence per line as "[s1] Text of the sentence." (empty lines and lines starting with # are ignored), and timeline.json is a draft: each scene has "id" and "anchors": ["s1", "s2"], with no "start" or "duration" (they are measured from the voice afterwards). The scene times are then unknown: do not use appearsBy.
        - The contract worker does not see these rules: its description gives the format of every file it writes (this one description may be longer than the limit).

        Model of DESIGN.md:

        """
        + MotionTemplates.Design + """


        Model of timeline.json:

        """
        + MotionTemplates.Timeline + """


        Model of a *.motion.json file:

        """
        + MotionTemplates.SceneAssertions;

    private const string WorkerRules = """
        - Read DESIGN.md and timeline.json before writing anything; if your subtask creates them, write them first.
        - Use the tokens of the contract (colors, fonts, type scale, safe margin, curves, durations, transitions); never a loose value.
        - Place things in time relative to the anchor of your scene (its start in timeline.json), never at an absolute time of the video.
        - In a Remotion project the composition to render is registered with the id in "composition" of timeline.json, or "Main" when it has none.
        - In a Remotion project the duration reaches the composition through calculateMetadata, which reads timeline.json.
        - In a HyperFrames project, the root element of a scene file (mounted with data-composition-src) has id="root" and is styled by #root, never by a class; every element with data-start has its own id, and a decoration that goes past the frame on purpose has data-layout-allow-overflow.
        - In a HyperFrames project, an animated text element is only as large as its text (width: fit-content, no safe margin as its padding) and is not itself a clip (class="clip", data-start): a clip fills the frame, and any movement then takes its box out of the canvas. Put it inside a clip, which holds the margin and the centering: <div id="intro-stage" class="clip" data-start="0" data-duration="4"><h1 id="intro-title">Title</h1></div>. This wins over the AGENTS.md or CLAUDE.md of the project, which ask for class="clip" on every timed element: the words and titles are timed by the timeline, not by data-start.
        - Text split into one element per word keeps a visible space between the words: JSX, flex and inline-block drop it, so set a gap of at least 0.3em. An em is of the element that has the gap: put the font size on that container, not on each word, or 0.3em of a 16px default leaves the words glued. Do not scale a single word: it eats the space beside it.
        - Each scene draws the motif of the contract behind its text, moving slowly until the last frame of the scene: once the text is in, the picture never stops.
        - In the first scene of the video the main element is already visible in the first frame: it comes in by moving or growing, never from opacity 0.
        - Do not render, preview or run the project: the checks run afterwards and come back to you as findings.
        """;

    private const string Rubric = """
        1. hierarchy: in each frame it is clear what to read first, second and third.
        2. palette_typography: colors and typefaces are the ones of the design contract.
        3. composition: the frame is balanced and has room to breathe; nothing is crammed or left adrift. The message is large: a sentence takes at least half of the width of the frame, a word alone at least a quarter; small text lost in an empty frame does not pass.
        4. legibility: text and key shapes read against the background actually behind them, and words are separated by clear spaces, about as wide as a letter "n" (glued or nearly glued words like "Theteamplans" do not pass).
        5. continuity: neighboring scenes look like parts of the same piece.
        6. content: what the scene shows is what was asked for.
        Overflow, overlap, numeric contrast, minimum size and timing are measured by automated checks: do not judge them.
        """;
}
