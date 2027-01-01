using Capataz.Core.Kinds.Engines;

namespace Capataz.Core.Kinds;

/// <summary>
/// The rules of a <c>motion</c> job whose request directs the film: cuts on the beat, transitions with a reason, framing and 3D.
/// <c>DESIGN.md</c> turns them on with <c>style: directed</c>, and they win over the rules of the plain film, which keep text in the
/// center over one glow.
/// </summary>
internal static class MotionDirection
{
    /// <summary>The line of <c>DESIGN.md</c> that turns the mode on.</summary>
    public const string Marker = "style: directed";

    /// <summary>What directs the film in <c>DESIGN.md</c>: the lead decides it and the worker of the contract writes it.</summary>
    private const string ContractRules = """
          "## Shots": for each shot, its start and end in seconds inside the scene, what is on screen, where (left third, close-up, full frame), its size, what moves, from where to where, and the camera.
          "## Cuts": for each pair of scenes, the transition, why it is there, and the handoff: the object, position, size, color and direction of movement that are equal in the last frame of one scene and in the first of the next. Both scenes draw that same state. The object is one that the two scenes already have (the subject, a card with its content, the motif, the field itself), never an empty box laid over the frame for the cut. A cut may also be only the direction and the speed of the camera, with nothing in common on screen. At least four different transitions in the film.
        - Field: "## Shots" opens each scene with the color that fills the frame. A film on one field looks like a slide deck, so use at least three (the dark one, the accent color edge to edge and a light one, when the palette has them), and never the same in more than two scenes in a row. On each field, say the color of the text and of the panels. A scene in 3D goes on the accent or on a light field when its objects are dark, and the last scene is not on the same field as the one before it.
        - Panels: the fill of a card, window or terminal has a contrast of at least 3:1 with the field behind it, and the ratio is written next to the pair. A surface one step lighter than a dark background (about 1.1:1) does not count, whatever the palette calls it, and a thin border does not save it: on a dark field the panels are the light or the accent color with dark text; on a light or accent field they are dark. What a panel shows fills at least two thirds of it in every shot: when what it says is one line, that line is as big as a title or the panel is small. List what else is in it (the lines before, the files, the steps), never a number the request does not give.
        - Scale: in every shot the subject takes at least half of the width or of the height of the frame, and its size in px is written. Two shots in a row never have the same size and place. The title and the subject each have their own area, written as x, y, width and height, and nothing else enters the area of a text.
        - Pace: no shot lasts over 3.5 seconds, except the one that closes the film: a film of 40 seconds has at least 14 shots, and at least three of them last 1.5 seconds or less. In each shot something new comes in, changes or leaves every second. Write the number of shots and the longest one at the end of "## Shots".
        - Titles: the title has the same place in at most two scenes; in the others it goes to another third, to the bottom, beside or behind the subject, or there is none because the subject says it. The words the scene exists for (a result, a command, a name) are at least as big as a title, never the caption of a small card.
        """;

    public const string LeadRules = $$"""

        A directed film. When the request asks for any of dynamic editing, transitions other than a cut or a crossfade, kinetic type,
        varied framing or 3D, DESIGN.md has "{{Marker}}" in its YAML and these win over the rules above:
        - Free: where the text goes, the background of each scene, the motif (the request's own, or a simple object of the subject) and the transitions. The rules on centered text, the glow and transparent scenes do not apply.
        - Order of the subtasks: the contract; the kit (src/kit/**: theme.ts with the tokens, motion.ts with the easings, springs and the staggered text, and, with 3D, Stage3D.tsx with canvas, lights, materials, camera and a function that gives the pixel where a point of the 3D space is, for the labels), which depends on the contract; the sound; one subtask per scene, which depend on the kit; the assembly. A subtask of a scene never waits for another scene.
        - 6 to 9 scenes for 40 s, of different lengths. A scene over 4 s has two or three shots: the framing, the camera or the subject changes inside it.
        - Besides the tokens, DESIGN.md has the two lists below, and the description of the contract dictates them line by line, with your choices already made:
        {{ContractRules}}
        - Each scene subtask says in one line the idea of the scene, the shots it owns by name and the exact text on screen, and points to DESIGN.md for the rest.
        - 3D tells the story: say the object, the parts it is built from (at least four, with what is on the face the camera sees), the material of each, the lights and the path of the camera. A plain box with a label is a placeholder, not an object. Scenes in 3D are not neighbors when the request allows it: each one opens its own WebGL canvas.
        - A mark, logo or picture the request gives is used from its file, in 2D and in 3D (an SVG is loaded with SVGLoader and extruded), never redrawn from boxes and cylinders: the scene subtask names the file.
        - The kit subtask gives the signature of what it exports in its description, and every scene subtask repeats the names it uses.
        - A film with sound has a subtask that writes scripts/audio.mjs (plain Node, no package, a seeded noise) and runs only it, so that public/audio.wav exists: the beat, and one effect on the frame of each cut, both read from timeline.json. It is mixed to be heard: the sum goes through a soft clip (Math.tanh) and is scaled to a peak of -1 dB, with the beat present from start to end and the integrated loudness (LUFS) near -16, which the script measures and prints: a mix heavy on bass measures quieter than its RMS. The assembly plays it with <Audio src={staticFile("audio.wav")}>.
        - timeline.json also has "bpm": the start of each scene falls on a beat (60 / bpm seconds, in whole frames). Its start and duration are in seconds, never in frames (7.5, not 225), in what you ask of the contract too.
        """;

    public const string WorkerRules = $$"""

        When DESIGN.md has "{{Marker}}", these win over the rules above on centered text, the glow, transparent scenes and what the root draws:
        - When your subtask writes DESIGN.md, it is the shooting script, and it has, whatever the request to you left out:
        {{ContractRules}}
        - The assembly makes every transition of "## Cuts": scenes one after the other with a plain cut between them are not finished. Each scene is mounted once in the whole film, in one <Sequence> from the start of its entrance to the end of its exit, and the transition is a wrapper around it whose style (transform, clipPath, opacity) depends on the frame. The same scene in a second <Sequence>, for its entrance or its exit, starts over from its first frame, and the picture jumps.
        - A transition keeps a scene mounted some frames past its duration: hold the last state there, and never read a keyframe after the last one.
        - When your subtask and DESIGN.md disagree on how something is drawn, DESIGN.md decides.
        - Follow "## Shots" and "## Cuts" of DESIGN.md: draw the first and the last frame of your scene exactly as the handoff says. Each scene paints its own background, edge to edge, in every frame.
        - Movement has weight: nothing goes linearly from A to B. Use spring() or Easing.bezier, a small anticipation, an overshoot of 3 to 8% and a settle; start related elements 2 to 5 frames apart, never all at once. Something always moves: after the entrance, a slow push of the camera or a drift that can be seen (at least 1% of the frame per second). In Main.motion.json keepsMoving has "maxStaticSec": 1.
        - Fill the scene with the field that DESIGN.md gives it. A panel has to stand out from what is behind it at the size of a thumbnail: light on dark, dark on light or on the accent color. Two grays close to each other disappear in the video, even with a thin border.
        - Nothing passes over a text that is being read: a cursor, a label or another panel goes beside it. Cards that overlap show each its own text whole, and a title is all on a panel or all out of it, never across its edge.
        - A panel never comes in empty: what it shows is on it from its first frame. Over a 3D scene, HTML covers the whole canvas: when a plate comes in behind a 3D object, the plate is 3D too, or the object and the text are drawn again over it.
        - What has come in stays: in the next shot a name or a title that is still there moves to its new place, and is never typed or assembled again.
        - A text over a 3D scene or a picture needs a plain area behind it in every frame it is read, also while the camera moves: frame the shot with room for it, or give it a panel of its own. White letters over light or amber objects are lost.
        - A text leaves by a cut, a mask or a movement out of its area, never by shrinking until it cannot be read.
        - The motif is drawn once in each frame: when the root draws it over the film, no scene draws another.
        - One focus at a time. Place the subject on a third or crop it past the edge on purpose, and leave the rest of the frame quiet. A big thing next to a small one, never five of the same size.
        - A panel has from its first frame the size its complete text needs, also while the text is being typed: no line may be cut by its edge. The typing cursor is inline, right after the last letter.
        - Text in pieces: split it into words or letters, each in an inline-block span inside a line with overflow hidden and a line height of at least 1.15, so that accents and descenders are not cut. A text that leaves the frame on purpose, or slides behind a mask, has data-layout-allow-overflow on it.
        - A cut happens in the middle of a movement: the scene that leaves accelerates in the last 6 to 10 frames, and the one that enters starts already fast and slows down.
        - In a Remotion project, see your scene before you say it is done, as its editor would. Run `node {{RemotionEngine.LookScriptPath}} <your scene file>` with a time limit of 5 minutes (the assembly and a repair of the whole film use --film instead of the file): it is allowed even when another line says not to run the project. It prints the path of a picture with frames in order, split by magenta lines, and the errors of the page. Open that picture with your read tool and look for: a subject too small or lost in the dark, text cut, covered or out of the frame, an empty box, three frames in a row that look the same, a first or last frame that is not the handoff. Correct what is wrong and look again, up to three times. Never commit the picture.
        3D, in a Remotion project:
        - Use <ThreeCanvas width={width} height={height}> of @remotion/three, with the size of useVideoConfig(), one per scene. Compute every position, rotation, camera and light from useCurrentFrame(); never useFrame, a clock, OrbitControls or Math.random() (use random("seed") of remotion).
        - Move the camera inside the canvas: const { camera } = useThree(); set camera.position and camera.lookAt(...) in useLayoutEffect that depends on the frame. The camera prop is read only once.
        - A <Sequence> inside ThreeCanvas needs layout="none". HTML, a <div> included, never goes inside ThreeCanvas: put the text in an <AbsoluteFill> over it.
        - Light it so that it can be seen: one key light (intensity 3 or more), one rim light behind in the accent color, a weak ambient one, and an emissive material on what should glow. metalness above 0.6 without an environment map renders black. No environment, font, texture or model from the internet.
        - The stage of the kit makes a material look real, with what comes in three: toneMapping: THREE.NeutralToneMapping in the gl prop, which keeps the colors of the palette (the default one washes them out); reflections, with scene.environment = new THREE.PMREMGenerator(gl).fromScene(new RoomEnvironment(), 0.04).texture in a useLayoutEffect (three/examples/jsm/environments/RoomEnvironment.js) and scene.environmentIntensity near 0.5; and shadows, with the shadows prop, castShadow on the key light and on the objects, and receiveShadow on the ground.
        - Build objects, not primitives: RoundedBoxGeometry (three/examples/jsm/geometries/RoundedBoxGeometry.js) in place of a box, smaller parts on the faces that show (a slot, a screen, a seam, a light), two or three materials that differ in roughness and metalness, and each part moving a little after the one that holds it.
        - An object has to stand out from the field: a dark one goes on a light or accent field, or gets a light face and a strong rim. If the frame in black and white is all dark, it is wrong.
        - An object on the ground stands on it in every frame, also while it falls, squashes, turns or grows: compute its height from its lowest point. One that sinks looks cut.
        - A label of an object in 3D stays by it in every frame: get its pixel from the kit (project the point with the camera of that frame), never a fixed place on screen.
        - Give it depth: something near the camera, the subject and something far, with <fog attach="fog" args={[background, near, far]} />.
        - An SVG gets volume with SVGLoader of three/examples/jsm/loaders/SVGLoader.js and ExtrudeGeometry: center it, scale it down and flip y (scale y is negative). Load it with fetch(staticFile(...)) between delayRender() and continueRender(), or paste the path in the file.
        - Create geometries and materials in useMemo; many equal objects are one <instancedMesh>.
        """;

    public const string Rubric = $$"""

        When the design contract has "{{Marker}}", judge criterion 3 and the frames by these instead: text and subject may be anywhere in the frame, and an off-center or cropped subject passes when it is clearly on purpose.
        7. framing: neighboring scenes differ in framing, scale or point of view, and the color that fills the frame changes along the film. A small subject lost in an empty frame, a panel that is hard to tell from the background, or the same centered title over an empty background in most scenes does not pass. Neither does a settled frame with a panel that is more than half empty, or with half of the frame empty around small things.
        8. depth_3d: a label sits by the object it names, and no empty rectangle covers the frame, and no object is cut by the ground it stands on. When the request asks for 3D, the 3D frames show a lit object with volume that can be recognized, and built from parts. A black, empty or flat frame, plain rounded boxes, or primitives with no meaning, does not pass.
        9. finish: frames look designed: aligned, with a clear scale and detail. Default-looking boxes, stray shapes, the same motif drawn twice in a frame, a line over a face or a text, and unfinished areas do not pass.
        A frame marked "cut" is in the middle of a transition: blur, crop and partial shapes there are not findings.
        """;
}
