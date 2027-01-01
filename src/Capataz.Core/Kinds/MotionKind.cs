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
        - The first subtask is the contract, with no dependsOn. Only it lists contract files in "files": DESIGN.md, timeline.json, **/*.motion.json and, only with a voice made here, narration/script.md.
        - Then one subtask per scene, each owning exactly one file.
        - No scene defines a color, font, margin or duration outside the contract.
        - The message of a scene is large: a word alone uses "display", a sentence uses "title" (smaller only when it does not fit two lines). "body" and "caption" are for what supports it.
        - Honor the existing visual design. For a new contract choose a motif appropriate to the brief, for example a soft glow behind text, or no motif for a minimal design. If used, the assembly draws it once, behind every scene, and it moves without a jump from the first to the last frame of the video; the scenes have no background and draw no motif.
        - The subtask of a scene gives the lines of its sentence, at most two, of similar length and broken where the sense pauses, never a word alone on the second one ("One lead plans," / "the workers execute"). One key word may use the accent color.
        - Text that comes in piece by piece is complete at least 1.5 s before its scene ends, so it can be read: the scene is long enough for that, and the scene subtask says when the last piece is in.
        - The acceptance of each scene names the assertions of the contract that the scene has to meet.
        - In a Remotion project, the root composition has the id in "composition" of timeline.json, or "Main" when it has none.
        - The assembly (root composition, transitions) is the last subtask and depends on every scene.
        - Only for a local correction to one existing scene, if DESIGN.md, timeline.json and the scene file already exist, return an atomic plan with just that existing scene file (under scenes/). Keep the timeline, contract, durations, other scenes and assembly unchanged. For creation, timing, narration or shared design changes always use the full plan above.
        - The assertions are one file next to the root composition, named after it (index.motion.json for index.html), covering every scene; its selectors start with the scene id (#intro-title) and name elements inside the scene, never the root of the scene. bySec is a time of the video, the start of the scene plus the time inside it. "before" names two elements that come in, never a container that is on screen before its content. keepsMoving appears once, without withinSelector: with a selector it counts the whole film, so a scene that starts later always fails.
        - narration/script.md is what makes Capataz speak the text (tts): put it in "files" of the contract only when the request wants a voice that nobody has yet. Not when the person records the voice, gives an audio file, wants silence or music only, or when narration is just the subject.
        - With that voice, the contract also writes narration/script.md, one sentence per line as "[s1] Text of the sentence." (empty lines and lines starting with # are ignored), and timeline.json is a draft: each scene has "id" and "anchors": ["s1", "s2"], with no "start" or "duration" (they are measured from the voice afterwards). When the request asks for a length, the root also has "requestedDuration" with it in seconds. The scene times are then unknown: do not use appearsBy. The voice is written to narration/voice.wav before the scenes start, and the assembly plays it from the start of the video.
        - The contract worker does not see these rules: its description gives the format of every file it writes (this one description may be longer than the limit).

        Model of DESIGN.md:

        """
        + MotionTemplates.Design + """


        Model of timeline.json:

        """
        + MotionTemplates.Timeline + """


        Model of a *.motion.json file:

        """
        + MotionTemplates.SceneAssertions
        + "\n"
        + MotionDirection.LeadRules;

    private const string WorkerRules = """
        - Read DESIGN.md and timeline.json before writing anything; if your subtask creates them, write them first.
        - Use the tokens of the contract (colors, fonts, type scale, safe margin, curves, durations, transitions); never a loose value.
        - Place things in time relative to the anchor of your scene (its start in timeline.json), never at an absolute time of the video. Only the *.motion.json files are the other way round, as the next rule says.
        - In a *.motion.json file every time (bySec) counts from the start of the video, not of the scene: the start of the scene in timeline.json plus the time inside it. A title that is in 2.5 s after the start of a scene that starts at 4 s has "bySec": 6.5.
        - In a Remotion project the composition to render is registered with the id in "composition" of timeline.json, or "Main" when it has none.
        - In a Remotion project the duration reaches the composition through calculateMetadata, which reads timeline.json (at the root of the project: src/Root.tsx imports "../timeline.json").
        - In a Remotion project the root composition mounts each scene in its own <Sequence from={start} durationInFrames={duration}> (or TransitionSeries.Sequence), in frames of timeline.json: without one a scene stays mounted for the whole video and covers the others. Inside it useCurrentFrame() starts at 0, and that holds for everything in it, a crossfade wrapper included: nothing takes a "from" prop or subtracts the start of the scene, or it shows up late, after an empty stretch.
        - The API of Remotion: <Sequence> takes elements as children, never a function (it renders nothing); "easing" takes a function, Easing.bezier(0.16, 1, 0.3, 1), never a CSS string; "remotion" exports no Transition and no cubicBezier; the input range of interpolate only grows. A crossfade is each scene fading its own opacity with interpolate(useCurrentFrame(), ...) inside its Sequence.
        - In a Remotion project only src/index.ts calls registerRoot, and src/Root.tsx keeps exporting RemotionRoot with the <Composition>.
        - In a Remotion project every movement is computed from useCurrentFrame(): CSS animations, @keyframes and transitions do not follow the render.
        - In a HyperFrames project, the root element of a scene file (mounted with data-composition-src) has id="root" and is styled by #root, never by a class; every element with data-start has its own id, and a decoration that goes past the frame on purpose has data-layout-allow-overflow.
        - In a HyperFrames project, index.html mounts each scene with the id of its composition: <div id="intro-scene" class="clip" data-composition-id="intro" data-composition-src="compositions/intro.html" data-start="0" data-duration="4" data-track-index="0"></div>.
        - In a HyperFrames project, besides the root, only clips have data-start; loops have a finite repeat that covers the scene, never repeat: -1.
        - In a HyperFrames project, an animated text element is only as large as its text (width: fit-content, no safe margin as its padding) and is not itself a clip (class="clip", data-start). Put it inside a clip as large as the frame, which holds the margin and the centering: <div id="intro-stage" class="clip" data-start="0" data-duration="4"><h1 id="intro-title">Title</h1></div> with #intro-stage { width: 1920px; height: 1080px; box-sizing: border-box; padding: 6%; display: flex; align-items: center; justify-content: center; }. class="clip" gives no size: without the width and the height of timeline.json there, the box is as tall as the text and the text stays at the top. This wins over the AGENTS.md or CLAUDE.md of the project, which ask for class="clip" on every timed element: the words and titles are timed by the timeline, not by data-start.
        - Text split into one element per word keeps a visible space between the words: JSX, flex and inline-block drop it, so set a gap of at least 0.3em. An em is of the element that has the gap: put the font size on that container, not on each word, or 0.3em of a 16px default leaves the words glued. Do not scale a single word: it eats the space beside it.
        - A sentence takes at most two lines, each in its own container that does not wrap, broken where the sense pauses, with no word alone on the second one.
        - The text block is centered in the frame, in both directions, unless the contract says otherwise. In a Remotion project the root of a scene is <AbsoluteFill style={{ justifyContent: "center", alignItems: "center" }}>, never a div that takes its height from its content.
        - Text that comes in piece by piece is complete at least 1.5 s before the scene ends.
        - The root composition (index.html, or the composition of a Remotion project) paints the background color and the motif of the contract once, as its lowest layer for the whole video: centered behind the text, drifting and breathing slowly by at most 5% of the frame until the last frame. Scenes are transparent: no background color on html, body or the root of a scene, no glow, no line, no decoration of their own.
        - In the first scene of the video the main element is already visible in the first frame: it comes in by moving or growing, never from opacity 0.
        - Do not render, preview or run the project: the checks run afterwards and come back to you as findings.
        - A *.motion.json file has exactly this format (the field is "kind", never "type"), with the ids of your scenes; a repair corrects its assertions and never empties the list:

        """
        + MotionTemplates.SceneAssertions
        + "\n"
        + MotionDirection.WorkerRules;

    private const string Rubric = """
        1. hierarchy: in each frame it is clear what to read first, second and third.
        2. palette_typography: colors and typefaces are the ones of the design contract.
        3. composition: the frame is balanced and has room to breathe; nothing is crammed or left adrift. Once its text is complete, a scene has the text block in the middle of the frame, with as much room above as below, unless the contract asks for another place: text stuck in the upper or lower third does not pass. The message is large: a sentence takes at least half of the width of the frame, a word alone at least a quarter; small text lost in an empty frame does not pass.
        4. legibility: text and key shapes read against the background actually behind them, and words are separated by clear spaces, about as wide as a letter "n" (glued or nearly glued words like "Theteamplans" do not pass); no line or shape runs through the letters.
        5. continuity: neighboring scenes look like parts of the same piece.
        6. content: what the scene shows is what was asked for, and the message is there: in the middle frame of a scene the text, or the words that came in so far, is on screen and opaque, never an empty background or a whole sentence still fading in.
        Overflow, overlap, numeric contrast, minimum size and timing are measured by automated checks: do not judge them.
        """
        + "\n"
        + MotionDirection.Rubric;
}
