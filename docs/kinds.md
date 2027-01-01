# Delivery kinds

A kind says what a job delivers and how that is checked: `code` (the default), `motion` (a video made with code),
`document` (a PDF) or `general` (text and data: `.md`, `.txt`, `.csv`, `.json`, `.html`). The order of the request is: `kind` of the job, the job it continues, `kind` in `.capataz.json`, `code`.

In a folder or a thread of another kind than `code`, a request is a change, and the router can only answer it as a question when:

- it says that nothing is to change ("sem alterar nenhum arquivo", "do not change anything", "read-only"), not only a part of it: "Não altere os arquivos do
  tema" does not turn an order into a question; or
- every sentence ends with `?`, and it does not open with a request ("pode", "poderia", "consegue", "dá para", "tem como", "que tal", "can", "could", "would", "will you").

`--question` settles it: the request is answered and nothing changes.

## Starting a project

```
capataz new motion <folder> [--engine hyperframes|remotion] [--three] [--install-skills]
capataz new document <folder> [--engine typst|marp]
capataz new general <folder>
```

The folder must be missing or empty. The command runs the engine's own scaffold (video only), writes `.capataz.json`, the
models of the contract (video) or an entry file (document; `general` has none) and `.gitignore`, and makes the first commit. It needs no server.
The name of a video folder takes lowercase letters, digits, dots, hyphens and underscores.

`--three` makes a Remotion project with three.js, for 3D scenes: it declares `@remotion/three`, `three`, `@react-three/fiber`, the
post-processing and the transitions in `package.json`, in versions that work together. Run `npm install` in the folder.

It does not install the engine's agent skills: HyperFrames puts them in the user's own folders, where every project sees
them. `--install-skills` installs them; to do it yourself: `npx hyperframes skills update`, or `npx remotion skills add` in the
project.

| Engine | Needs | Note |
|---|---|---|
| `hyperframes` | Node.js, `ffmpeg`, `ffprobe` | the only one with an audit of the layout |
| `remotion` | Node.js, `ffmpeg`, `ffprobe` | free for teams of up to 3; larger companies need a license |
| `typst` | `typst` (`winget install Typst.Typst`), Node.js | reports, letters, papers |
| `marp` | Node.js and a Chrome, Edge or Firefox | slides; the CLI is fetched by `npx` |

## The flow

1. **Contract.** The first subtask writes what the others share (`DESIGN.md`, `timeline.json`, the theme); no other subtask
   may change it. A document needs one only when the plan has more than one subtask.
2. **Narration** (video, when the contract has a script): the voice is made and measured, and sets the times of the scenes.
   A request that asks for narration, a voice or a transcription, in Portuguese or English, is always planned, because a video
   run directly has no such step; `skipPlan` still wins. The words of the request decide nothing else: a voice is made only when
   the plan puts `narration/script.md` in the contract, which it does not do when a person records the voice, a file is given or
   silence is asked for. When the request speaks of a voice and none was made, the finished job says so in a warning. A film with a voice made here and no sound blocks (`audio_none` in `geometry`, `no_audio` after the
   render); in any other, silence is a note. The voice needs Python 3 with `kokoro-onnx` and `soundfile`: `capataz doctor` says
   whether they are there, and without them a plan with a script stops before any worker (`narration_voice_missing`), with the
   command to install them. `narration/voice.wav` is committed even when the repository ignores audio. A draft of
   `timeline.json` may carry the wanted length as `requestedDuration`, in seconds, at its root: when the voice ends more than 1 s away
   from it, the job goes on and records both (`requestedSeconds` in `contract.prepared`).
3. **Scenes or parts**, one file per subtask, in parallel; the last subtask puts them together.
4. **`integration` stages** on the merged commit; blocking findings go to a repair. A repair that leaves the delivery worse is
   taken off the branch: more blocking findings or more warnings than the best commit so far, or an earlier stage that fails. It
   sees only what the stages report ([jobs.md](jobs.md#check-stages)).
5. **Visual critic**: a model that takes images looks at the stills or pages, with up to 3 images attached to the project as
   reference. Each still has its edge outlined and a label with its time and what it is ("4.2s, entrance, 0.2 s after the cut"). An
   entrance may be incomplete, and the critic is told not to reject a scene for that alone: its settled frames count. What it blocks goes to a repair, and it looks again at the result (at most two repairs, and one more after one that made it worse). In `general`, the
   **text critic** reads the files instead, against the request.
6. **`final` stages**: the render, kept as the `final` file of the job.

`testCommand` is optional in `motion`, `document` and `general`: the stages do the checking. The details of each step are in
[jobs.md](jobs.md).

### A directed film

A request for dynamic editing, varied transitions, kinetic type, varied framing or 3D gets `style: directed` in the YAML of `DESIGN.md`.
It replaces the rules of the plain film (text in the center, one glow, only cuts and crossfades) for the lead, the workers and the
visual critic: the contract lists every shot and every cut, a kit in `src/kit/` comes before the scenes, and scenes start on a beat.

In a Remotion project the workers see their own scene before they deliver it: Capataz leaves `.capataz/look/look.mjs` in the worktree
(ignored by git), which draws nine frames of a scene file, or sixteen of the film with `--film`, in one picture. A model that takes no
image only reads the errors of the page.

With `three` in `package.json`, `geometry`, `stills` and `render` run with the OpenGL of `remotion.config` or, without one, `angle`
(`swangle` on Linux), so that the three stages draw the 3D the same way.

## Stages of each engine

| Engine | `subtask` | `integration` | `final` |
|---|---|---|---|
| `hyperframes` | `lint` | `geometry`, `stills` | `render` |
| `remotion` | `lint` | `types`, `geometry`, `stills` | `render` |
| `typst`, `marp` | | `compile`, `pages`, `facts` | `render` |
| none (`general`) | | `outputs`, `facts` | |

Only `geometry` measures the layout. Without it (documents) nobody but a model looked at the result, so the job
ends with `unverified: true`. A video whose `geometry` stage passed and whose visual review approved it is verified, also without
a `testCommand`; the automatic merge still asks for a `testCommand`.

In `geometry`, errors block and warnings do not, except those of the rules in `Checks:PromoteWarnings`: by default frozen or
static picture and content outside the canvas. Warnings about editing in the HyperFrames Studio stay warnings.

In a Remotion project, `geometry` reads the page of each planned frame and of one at each half second of the film, and blocks what lasts half a second or more:
text out of the frame, clipped, too small, without contrast, over another text, partly hidden by a panel or across the edge of one
(`covered`), or against one side of its panel with room left on the other (`at_edge`). A large panel with nothing on it, which
hides what is behind it, blocks too (`empty_panel`). It also blocks a scene of `src/scenes/` that is mounted a second time in another `<Sequence>` (`restarted`): its clock goes
back to 0 and the picture jumps, as when a transition draws the scene again.

To what HyperFrames reports, `geometry` adds what the HTML and CSS of the film say, with no browser:

- `scene_container_collapsed` blocks: a container that centers its content in both directions, is alone in its scene and has no
  height (or, out of the flow, no width) of its own. Its box is as tall as the text, which then stays at the top of the frame.
  `class="clip"` gives no size. A container with an offset, a margin, a width or a background of its own, one that shares the scene
  with something else and one that holds something as tall as half the frame are not reported, so text that is off center for
  another reason is still up to the visual review.
  Large equal padding or a line-height as tall as the frame counts as a size. It only warns when the page links a stylesheet, or a
  script sets a size on the container, since neither is followed.
- `motion_out_of_order` only warns when both elements appear in the same frame and the second is a container with no text or paint
  of its own: it is there before what it holds comes in.

In a Typst document, `compile` reports each error (`typst_error`) and warning (`typst_warning`) with its file and line. Errors
block; a warning, such as a font this machine does not have, does not. Typst reports errors in layers, so a repair that solves the
first ones and uncovers new ones may be undone.

`outputs` runs no command either, and looks only at the outputs this job added or changed. It blocks when:

- the job wrote no output (`output_missing`), or one is empty (`output_empty`);
- a `.json` does not parse (`json_invalid`), or it or a table is in UTF-16 (`not_utf8`);
- a `.csv` or `.tsv` has a blank header (`csv_header`), rows with another number of columns (`csv_columns`) or a quote that never
  closes (`csv_quote`). The delimiter is the `,`, `;`, tab or `|` that fits the header and the rows;
- a relative link of a `.md` leads to no file of the repository or of the folder (`broken_link`). Addresses, anchors and code are
  not looked at.

Any other extension only has to have content.

`facts` runs no command: Capataz compares what the job wrote with what the job was given.

- **Audited**: in `general`, the outputs the job added or changed. In `document`, the text files it added or changed (`.md`, `.typ`, `.txt`, `.csv`, `.json`, `.yaml`, `.html`, `.svg`, `.bib`).
  Left out: the contract (`DESIGN.md`, the theme), configuration, the `README.md` of the root, comments, styles, the code of a
  Typst file and the front matter, except a Marp `header` or `footer`, also when it is a comment.
- **Sources**: the request with its issues, what was sent to a running worker, the earlier conversation (with the final message of
  each earlier worker, so what one of them made up there counts as given), the instructions, notes and text attachments of the
  workspace, and the text files of the commit the job started from (up to 512 KB each and 4 MB in all, the smallest first). A file
  the job wrote is never a source.
- **Findings**: an e-mail, a site or a phone number that no source has blocks (`ungrounded_entity`); a date, a time or a number
  with the form of a local phone only warns, and the figures are only a note, since they may be the result of a sum. Values are
  compared, not spellings: `R$ 1.234,56` is `1,234.56`, and `05-09-26` is
  `5 de setembro de 2026`. It is also `9 de maio de 2026`: a date that can be read both ways confirms both, so an exchange of day and
  month there is not found. A figure is also known when a simple sum over the tables of the sources (CSV, TSV or Markdown) gives it: the
  total, the average or the row count of a table; those of a group named in the same line, or its share; and the share one given
  number of the sentence is of another. With more than one group in the line, each figure is of the group beside it. Nothing is
  confirmed when the line leaves something out ("sem canceladas", "excluding refunds"), nor the total of a table whose rows have more
  than one status (paid, canceled). The other figures come in one note, "calculated or not found in the sources, check",
  which no repair reads (it blocks when `DatesAndNumbers` is `blocking`), with the place of each: the product of two columns,
  or a total after rows were dropped, is there even when it is right. A page of a
  known site is still unknown when only the site was given, and `1234-5678` is a phone only
  when its sentence, its column title or its JSON key has a word such as "phone", or right after "contato" or "reservas";
  otherwise it warns, unless it is a range of years or pages.
- **Draft markers**: `TODO`, `TBD`, `Lorem ipsum` and `[inserir ...]` block (`draft_marker`). When people mention that marker,
  in the request, its issues or an earlier request, it only warns: it may be the subject ("document the TBD state"). It still
  blocks when they refuse it right there ("no TBD left", "sem TBD"). What a worker answered does not count, nor does the
  repository, unless the line is the same. `[Insert Table]`, the name of a command, only warns.
- **When a source cannot be read**, contacts only warn, and the finding names it: an attachment that is an image, a PDF, an Office
  file, audio or video; a PDF or Office file of the repository (not its images); a file above the limits; a web research the lead
  was given. With nothing to audit, or when the audit breaks, a finding says so and the job goes on.

It cannot tell a true fact from a false one, nor see names, quotes or numbers written in words; the `grounding` criterion of the
visual review looks at those. In `general`, that of the text review does. There, sending the reader to a channel, place or
person nobody gave blocks, and a contradiction of the sources delivered with no note to the reader is a warning, or blocks when
it changes what the reader would do. Severities and the switch are in `Checks:FactualAudit` ([config.md](config.md#checks-and-media));
turning it off also turns off the check of draft markers.

The times of `timeline.json` are seconds. A file whose whole times can only be frames (10 minutes or more in total, no scene under two seconds of
frames) is read as frames, which is how its composition reads it.

In a Remotion project the composition to render has the id in `composition` of `timeline.json`, or `Main` when it has none.

The entry file of a document is in the root: `main.typ`, or the only `*.typ` besides `theme.typ`; `main.md`, or the only
`*.md` whose front matter has `marp: true`. With `engine` in `.capataz.json`, only that engine is tried. With no entry file,
or more than one and none named `main`, a blocking `setup` stage says so. Marp loads `theme.css` when the root has one.

## Browser stage

The one stage a `code` job may have. It runs at `integration` when `Capataz:BrowserChecks:Enabled` is on and the
repository's `.capataz.json` has `previewCommand` and `previewUrl` ([config.md](config.md#repository-fields-capatazjson)).
The preview starts in a clean worktree of the commit, and each page of `visualChecks` is opened headless in the installed
Edge or Chrome through the DevTools protocol.

Each page leaves a screenshot, kept as a `preview` artifact, and `warning` findings: `browser_console`,
`browser_exception`, `browser_http` (status 400 or more), `browser_network`, `browser_setup` (the check could not run) and,
with `BrowserChecks:VisualCritic`, `browser_visual`. They do not block the delivery, unless
`BrowserChecks:FailOnConsoleError` (console errors and exceptions) or `BrowserChecks:FailOnHttp5xx` is on: those findings are
then `blocking` and start a repair. A failure to run the check never blocks.

## Where a `general` job delivers

Its workers write the outputs themselves, in `out/` or where `outputs` in `.capataz.json` says. So, unlike a video or a PDF:

- **They are part of the commits**, even when the repository ignores `out/`, and reach your folder with the merge. From then on git
  tracks them, and the next job can read and change them. An output whose glob starts with a wildcard (`**/*.md`) is not taken from
  an ignored folder, and neither is anything in `node_modules` or in a folder whose name starts with a dot. What `setupCommand`
  or `copyFiles` put in the worktree and nobody changed is not committed, ignored or not. The contract (`.capataz-work/BRIEF.md`) and the parts (`.capataz-work/parts/`)
  are no output, unless a glob starts by that folder (`.capataz-work/parts/**/*.md`): `**/*.md` does not count them.
- A text or data file the job left anywhere else reaches your folder too, so the `outputs` stage points it out
  (`output_misplaced`). What happens depends on two things, with no verb read: whether the outputs have anything, and whether the
  request, what was sent later or the instructions of the project mention the file.
  - Nothing in the outputs, and the file, its folder, the root, the folder of the project, a place beside something, new names,
    subfolders or one file for each thing are mentioned nowhere: it blocks. The repair moves the content to the outputs, with its
    folders and never over another file, and leaves the old file empty; Capataz removes that file, never another.
  - Nothing in the outputs, and the request has the name or a folder of the file: it is the delivery, checked, audited and
    reviewed like an output. Unless the request has the whole name, a warning says so. When the mention is a refusal ("não grave
    em notas") or only one of the other signs above, the job also ends with `unverified: true`.
  - The outputs have the delivery: the file stays where it is, with a warning, `unverified: true` with the files named, and no
    automatic merge.
- A file of yours that the job changed, deleted or renamed, in any folder, and that the request does not mention: a warning that
  names it, `unverified: true` and no automatic merge, since the merge would do the same in your folder. A deletion is always
  said. What you committed yourself, also while the job was open, is no change of the job.
- A file of any other type (`.xlsx`, `.py`) outside the outputs is never moved, and nobody reviews it: the same warning and
  `unverified: true`, asked for or not.
- `output_unchanged` is a warning that names what `setupCommand` or `copyFiles` left where the delivery goes and the job did not write.
- In a folder without git, `out/` stays out of the history except for these files. What you put there by hand is not seen by the
  workers: keep the inputs elsewhere in the folder, or attach them.
- When the merge brings an ignored file that is in your folder with another content, yours is renamed to `<name>.anterior.<ext>`.
  So is a folder with ignored files that has the exact name of a file the merge brings.
- When a file the merge has to replace is open in another program, nothing is changed and the answer, `locked`, names the file.
- They are kept as `final` files of the job too, when the `outputs` stage passes.

A long task has `.capataz-work/BRIEF.md` as its contract and its parts in `.capataz-work/parts/`. Both are committed and reach your
folder with the merge, out of the way of your own files: a `BRIEF.md` of yours in the root is read by the workers and left as it is.

The job is verified when the `outputs` and `facts` stages passed and the text critic read and approved the delivered commit, for
`completeness`, `grounding`, `structure`, `tone` and `no_placeholders`. With `Checks:FactualAudit:Enabled` off there is no `facts`
stage, and the other two are enough. Without that it ends with `unverified: true`
([jobs.md](jobs.md#text-critic)).

The text review sends the request with its conversation, `.capataz-work/BRIEF.md` (without one, the `BRIEF.md` of the root), the delivered files, and the instructions, notes, text
attachments and repository files of the project's context to the provider in `Capataz:TextCritic:Provider` (Gemini by default) or,
when that one cannot serve, to `FallbackProvider` (Claude); of the files of the folder it sends the text ones the request names, by themselves or by their folder
with a slash at the end ("the minutes in atas/"), and only the names of the others.
`Capataz:TextCritic:Enabled: false` switches it off, and the job then ends with `unverified: true` ([config.md](config.md)).

## What was measured

Two rounds of real jobs on 23 December 2026, each request run once (only the two-scene video was repeated). The full
report, in Portuguese, is [M-generalista/relatorio.md](M-generalista/relatorio.md).

| | First round | After the fixes |
|---|---|---|
| Requests delivered | 13 of 15 | 8 of 8 |
| Verified | 9, 2 of them with an error in the content | 6, with no error seen in the content |
| Same two-scene video | 5 of 5 verified, 4 good to the eye | 3 of 3 verified, 3 good to the eye |
| `facts` | 39 warnings, all false; nothing blocked | 2 warnings, on values that were right |

- **"Verified" is no proof of the content.** `facts` has not pointed out a real error in a job yet; the text critic missed a wrong
  "largest sale" in the first round.
- **The guard against a worse repair** did not act in the first round. Two repairs there made the result worse to the eye, and
  no stage has a finding for that.
- **`output_misplaced` and `scene_container_collapsed`** have not acted in a real job, and no narrated video was finished: the machine had no voice.
- **False alarms of the visual critic** in the second round: 2 of the 3 videos were rejected for the entrance frame. The labels came
  after it, and so did sending the files of a named folder: neither was measured.

## What `.capataz.json` may say

| Field | Meaning |
|---|---|
| `kind` | The kind of the jobs of this repository. |
| `engine` | `hyperframes`, `remotion`, `typst` or `marp`. |
| `outputs` | `[{ "glob": "out/*.mp4", "role": "final" }]`: replaces the outputs of the kind. |
| `narration` | `{ "voice": "...", "language": "..." }`. |

Commands and MCP servers of the workers are set per kind in the server's configuration
([config.md](config.md#tools-by-kind-of-delivery-kinds)).

## Reading the result

The Preview tab of a job shows the final file on top and the stills or pages below, by scene and time; a file with more
than one round has a version selector. `capataz artifacts <jobId> --save <folder>` downloads the final files, and
`capataz_get_job` lists them with the findings. The diff alone does not show how the result looks.

The tab shows `.md` as a page, `.csv` and `.tsv` as a table, `.json` with one item per line and `.txt` as it is; `.html` is only
downloaded. The files come from a model, so tags in a `.md` are shown as text, images are not loaded and only `http(s)` links work.
A `.md` of more than 20,000 characters, with more than 3,000 runs of `*`, `_` or `~`, or nested too deep, is shown as text. With
more than one file, each opens on a click.
Of a large file it reads the first 512 KB and shows up to 100,000 characters, or 500 rows and 50 columns, and says so.

## Adding a kind

1. Name: a constant in `Contracts/JobKinds.cs`, and the choices in `Cli/McpTools.cs` and in the composer of the web.
2. Definition: a `<Name>Kind.cs` in `src/Capataz.Core/Kinds/` with a `KindDefinition`, and its line in `KindRegistry`.
   - `LeadRules` go in the lead's prompt; `WorkerRules` in every worker's.
   - `ContractFiles`, with `RequiresContract` (always) or `ContractWhenSplit` (more than one subtask).
   - `Outputs`: globs inside the repository, each with a role (`final`, `preview`, `intermediate`).
   - `Checks`: fixed stages. When they depend on the files of the commit, build them in `KindStageSource` instead.
   - When the workers write the outputs, add the kind to `JobKinds.CommitsOutputs` and `CheckStage.Outputs` to its stages.
   - A kind that delivers text adds `CheckStage.Facts` to its stages; `FactualAudit.Audits` says which files it reads.
   - `VisualRubric`: binary criteria for the visual critic; null = no visual review.
   - `TextRubric`: the same for the text critic, which reads the `final` outputs; null = no text review.
3. Tools: options in `Options/KindOptions.cs`, `ConfigSchema` and the web labels.
4. `Kinds` must not depend on `Jobs`, `Workers` or `Budget` (`ArchitectureTests`).

## Adding an engine

1. A class in `src/Capataz.Core/Kinds/Engines/`: `IMotionEngine` for video, `IDocumentEngine` for documents. A stage is a
   shell command; every name that comes from the repository is validated before it enters one.
2. Detection: `EngineDetector` (video) or `DocumentEngines.DetectAsync` (documents).
3. The scaffold and the name in `src/Capataz.Cli/NewProject.cs`.
4. One test of the commands and one of the detection.
