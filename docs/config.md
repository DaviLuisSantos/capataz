# Configuration

## Data backups

`Capataz.Backup.Enabled` defaults to `true`. The server checks the age of the newest regular ZIP
after one minute and every 15 minutes thereafter. `IntervalHours` defaults to 24 and `Keep` to 7
(both use a minimum of 1). `Directory` defaults to `<data>/backups`. Relative paths start at
the data directory. Use an absolute path for another drive. Keep the destination outside the
four trees being backed up. Restart the server after editing settings. Manual backups still work
when scheduling is disabled. See [backup and restore](backup.md).

## Layers

The code is the only default. Each layer overrides the one below it; the effective value of a key comes from the
highest layer that defines it.

1. **code**: `CapatazOptions` and the worker catalog. Fine tuning (models, rates, context sizes, cost ranks) lives here.
2. **base**: `config/base.json` (embedded in the binary as a fallback; `Capataz:BaseConfigPath` points to another file).
   Project policy only: model lists, free-tier limits and which features spend calls. It names no account or provider
   for a role, so it fits any machine.
3. **detected**: what this machine has (`claude`, `codex`, Antigravity, `dsh`, Ollama reachable, Gemini and OpenRouter
   keys present). It switches off what is missing and picks the provider of a role whose own is missing (see "Provider
   detection"); it never switches anything on.
4. **machine**: `<DataDirectory>/config.json`, the exceptions of one machine (`Budget.MonthlyMoneyUsd`, `Dsh.Executable`).
5. **env**: environment variables.
6. **cli**: server command line arguments.

Objects merge key by key, arrays and scalars replace, `null` deletes, and a list written as `[]` on a higher layer
replaces the lower list. `appsettings.json` keeps only `Logging` and `AllowedHosts`.

A guard test (`BaseConfigPolicyTests`) fails when `base.json` has a key that `CapatazOptions` does not have, or a value
equal to the code default. To change a default, change the code; to change the project policy, change `base.json`.

## What `base.json` holds, and why

| Key | Why it is policy |
| --- | --- |
| `Lead.GeminiGoogleSearch`, `Lead.WebResearch`, `Lead.Primer`, `Lead.PlanSkipSignals` | features that spend calls |
| `Gemini.Enabled`, `Ollama.Enabled`, `OpenCode.Enabled`, `OpenRouter.Enabled` | which providers may be used when the machine has them |
| `Gemini.FreeTierOnly`, `Gemini.FreeLimits` | the free-tier guardrail and limits |
| `Gemini.*Model`, `OpenCode.Models`, `OpenRouter.Models`, `OpenRouter.RouterModel` | which models are used |

`OpenCode.FirstOutputTimeoutSeconds` (default `30`; 0 = `OpenCode.IdleTimeoutSeconds` applies) is how long an OpenCode model may take to send its first event before the next of `OpenCode.Models` takes the run.

Provider choices, Antigravity profiles, worker switches and call allowances are personal: they go in the machine file,
`<DataDirectory>/config.json`. For example:

```json
{
  "Capataz": {
    "Lead": { "Provider": "gemini", "Fallback": "openrouter" },
    "Critic": { "Provider": "gemini" },
    "Router": { "Providers": ["gemini", "openrouter", "ollama"] },
    "Budget": { "ClaudeCallsPerDay": 40 }
  }
}
```

## Provider detection

When the provider of the lead, the critic, the visual critic, the text critic or the router is not available on the machine, and the machine file does not
set that key, the role takes the first available one in this order: `claude`, `codex`, `gemini`, `openrouter`, `ollama`.
`claude` and `codex` count as available when their executable is found, `gemini` and `openrouter` when their API key
variable is set, and `ollama` when it answers. The lead and the visual critic cannot use `ollama`. Detection does not check the login of a CLI.

With no provider for the lead, the server still starts, and `capataz doctor` and the startup log say what to install.

## Worker order (`Router.Order`)

`Router.Order` maps a task kind to an explicit worker list. `simple` is used for simple tasks, `default` for the rest:

- `simple`: opencode, gemini, codex, dsh, copilot, agy-gemini, agy-claude, claude
- `default`: gemini, codex, dsh, copilot, agy-gemini, agy-claude, opencode, claude

Ranking is: non-direct first, then health, then the position in the list (listed workers first, in order; unlisted
after), then the older criteria (simple, idle subscription, effective cost, money, name). A configured list replaces the
default, it never concatenates. `{"default": []}` turns the list off and restores the automatic ranking. Workers
without quota, with an open circuit or unhealthy are still excluded or demoted whatever the list says.

## Updates (`Update`)

| Key | Default | Meaning |
|---|---|---|
| `Update:Channel` | `beta` on a pre-release, `stable` on a final release | `stable` takes only final releases; `beta` takes every release, pre-releases included. `capataz update --channel` overrides it for one run. |
| `Update:Check` | `true` | The server looks for a newer release at start (after 1 min) and every 12 h. It only reports it (`GET /admin/update/available`, `capataz status`, Web UI); it never applies. |

## Inspecting the effective configuration

```
capataz config show                 # key = value
capataz config show --origin        # adds the layer: code, base, detected, machine, env, cli
capataz config show Router --origin # only keys under a prefix
capataz config show --json          # raw JSON from GET /config/effective
```

Secrets are shown as `***` when defined and are never returned in clear.

## Workspaces (`Workspaces`)

Files kept by a workspace, under `workspace-files/` in the data directory. Text and binary files have separate
size limits.

| Key | Type | Meaning |
| --- | --- | --- |
| `Capataz:Workspaces:MaxUploadedFileBytes` | int | Largest text file uploaded to a workspace, in bytes (default: `524288`, 512 KB). |
| `Capataz:Workspaces:MaxWorkspaceFilesBytes` | int | Total size of all text files in a workspace, in bytes (default: `5242880`, 5 MB). |
| `Capataz:Workspaces:MaxUploadedBinaryBytes` | int | Largest binary file uploaded to a workspace, in bytes (default: `26214400`, 25 MB). |
| `Capataz:Workspaces:MaxWorkspaceBinaryBytes` | int | Total size of all binary files in a workspace, in bytes (default: `262144000`, 250 MB). |

## Artifacts

Files jobs keep, under `artifacts/` in the data directory.

| Key | Type | Meaning |
| --- | --- | --- |
| `Capataz:Artifacts:MaxFileMb` | int | Largest file a job keeps as an artifact, in MB (default: `500`). |
| `Capataz:Artifacts:MaxJobMb` | int | Most a single job keeps, in MB (default: `2048`). |
| `Capataz:Artifacts:MaxTotalGb` | int | Most the whole artifact store keeps, in GB (default: `20`). |
| `Capataz:Artifacts:KeepIntermediateDays` | int | Days intermediate files are kept; 0 = forever (default: `7`). |
| `Capataz:Artifacts:KeepPreviewDays` | int | Days previews are kept; 0 = forever (default: `30`). |
| `Capataz:Artifacts:KeepFinalDays` | int | Days final files are kept; 0 = forever (default: `0`). |

## Plain folders (`PlainFolders`)

Jobs on folders that are not git repositories, of any kind; the request also has to accept the folder
([jobs.md](jobs.md#folders-without-git)). The history of an adopted folder lives under `folders/` in the data
directory.

| Key | Type | Meaning |
| --- | --- | --- |
| `Capataz:PlainFolders:Enabled` | bool | Accepts jobs on a folder without git (default: `false`). |
| `Capataz:PlainFolders:MaxFiles` | int | Most files a folder may have to be adopted (default: `20000`). |
| `Capataz:PlainFolders:MaxTrackedFileMb` | int | Files above this size are left out of the history, in MB (default: `50`). |
| `Capataz:PlainFolders:MaxCopiedFileMb` | int | Files left out of the history are copied into the worktree of a worker up to this size, in MB; a larger one is a link to the original (default: `200`; `0` = always a link). |

## Worker questions (`WorkerQuestions`)

Questions a running worker asks whoever created its job.

| Key | Type | Meaning |
| --- | --- | --- |
| `Capataz:WorkerQuestions:Enabled` | bool | Lets a worker ask a question while it runs (default: `true`). |
| `Capataz:WorkerQuestions:TimeoutSeconds` | int | Seconds a question waits for an answer before the worker goes on without it (default: `300`). |
| `Capataz:WorkerQuestions:InjectCapatazMcp` | bool | Gives the worker the Capataz MCP server, through which it asks (default: `true`). |

A job of any origin (Web UI, CLI, API or MCP) may receive a question, except a deferrable job and a round of a paired
set. The answer comes from the question card of the Web UI, from `capataz reply <jobId> "<answer>" [--question <id>]`,
from `/reply [@id] <answer>` in `capataz chat`, or over MCP (`capataz_reply_question`). `InjectCapatazMcp` only gives the
server to a code subtask (not a question or a chat) of such a job, with `Enabled` on and a worker that takes stdio MCP
servers (`claude` and the ACP workers). There it shows the question to the caller, the advisor and `capataz_check_compile`; the last one alone also brings the server to a run nobody would
answer (`Repair:WorkerCompileTool`). For `claude`, those runs go without
`--safe-mode`, which would also switch off the servers of `--mcp-config`; with `Lean` they get an empty
`--setting-sources` instead, so no settings, hooks or plugins of the user or of the repository load.

## Stuck workers (`StuckDetection`)

When a running worker is stopped before its time limit. They apply to subtasks and to repairs.

| Key | Type | Meaning |
| --- | --- | --- |
| `Capataz:StuckDetection:Enabled` | bool | Watches the runs of the workers (default: `true`). Off, none of the keys below apply. |
| `Capataz:StuckDetection:RepeatToolThreshold` | int | Times in a row the same tool call may be made (default: `3`). |
| `Capataz:StuckDetection:RepeatOutputThreshold` | int | Times in a row the same line may be printed (default: `3`). |
| `Capataz:StuckDetection:PingPongWindow` | int | Last tool calls looked at for two that only alternate; 0 = off (default: `6`). |
| `Capataz:StuckDetection:MaxIdleSeconds` | int | Seconds without any output before the worker is stopped; 0 = never (default: `600`). |

Any line of the worker counts as output. The time a tool runs, or a question waits for its answer, does not count as
silence. After 90 seconds the worker is shown as silent (`worker.silent`, then `worker.resumed` when it is back). At
`MaxIdleSeconds` the subtask commits what was done and another worker goes on from there; when there is no other, the same
one gets one more try. A worker stopped for a loop goes to the repair instead.

The workers with several models (`gemini`, `opencode` and `free-http`) do not stop at the first loop. In `gemini` and `free-http` the
model is told at the second identical call with the same result. At the third, or at the third round of a cycle of two to four calls,
it leaves the run and the next model goes on with what was done, told not to repeat those calls; a loop of a free model never
moves `opencode` to a paid one. Only when no other model can take over does the run end as `stuck_loop`.

## Runs without progress (`Trajectory`)

| Key | Type | Meaning |
| --- | --- | --- |
| `Capataz:Trajectory:EarlyEscalate` | bool | Stops the run when a limit below is reached; off, the rule is only recorded (default: `true`). |
| `Capataz:Trajectory:MaxCallsWithoutFileChange` | int | Tool calls without changing a file that stop a change task; 0 = off (default: `60`). |
| `Capataz:Trajectory:NudgeCallsWithoutFileChange` | int | The same, for a first notice in the worker's session; 0 = off (default: `20`). |
| `Capataz:Trajectory:SecondNudgeCallsWithoutFileChange` | int | The same, for a firmer notice; 0 = off (default: `45`). |
| `Capataz:Trajectory:MaxEditThrashPerFile` | int | Edits of one file, with the same tool error back after each, that bring a notice; 0 = off (default: `3`). |
| `Capataz:Trajectory:MaxNoChangeNudges` | int | Times a worker that ended without changing any file or saying why is sent back in its session before the task fails with `no_changes_confirmed`; 0 = off (default: `2`). |
| `Capataz:Trajectory:MaxRepeatedCall`, `MaxRepeatedError` | int | Times one call, or one tool error, may repeat in a run; 0 = off (default: `0`). |

A notice (`worker.nudged`) reaches only a worker that takes messages in its running session; for the others it is only
recorded (`delivered: false`), and the run goes on.

## Test strength (`TestStrength`)

For a job that asks for tests to be written, whether those tests catch a defect (see [jobs.md](jobs.md#test-strength)).
It only informs: it never fails the job nor holds the auto-merge.

| Key | Type | Meaning |
| --- | --- | --- |
| `Capataz:TestStrength:Enabled` | bool | Runs the check on jobs that have a test command and ask for tests (default: `false`). |
| `Capataz:TestStrength:MaxMutants` | int | Breaks tried, each with one run of the tests (default: `5`). |
| `Capataz:TestStrength:TimeoutSeconds` | int | Time limit of the whole check; what was measured until then is kept. 0 = no limit (default: `300`). |

## Linked directories (`linkDirectories`)

`linkDirectories` in the `.capataz.json` of a repository is a list of directories, relative to its root (for example
`["node_modules"]`), whose packages a task worktree links to instead of copying. It is the repository's choice, not a
key of the server configuration.

The folder in the worktree is a real one; each package (and `@scope/package`) in it is a junction to the package of the
**main repository**, and its files and dot folders are copied (`.cache` and `.vite` are not). **A worker that writes
inside a linked package changes the main repository.**

The `node_modules` folders of `copyDirectories` are also linked automatically, only when no copy-on-write clone is
possible and there is no `setupCommand`. The folders listed in `linkDirectories` do not depend on either condition.

Nothing is linked (the folder is copied) when:

- the task declares `package.json` or a lockfile among its files, or what it declares could not be read;
- git does not ignore the folder;
- the folder has a `.pnpm` layout, it or the worktree is not on a local NTFS drive (they may be on different ones), the
  system is not Windows, or a junction fails;
- a copy kept from a removed worktree can be reused;
- it is the verification worktree, which never links.

Entries of the folder that are already links (workspace packages) are left out. Before a dependency sync runs the
package manager, the links become copies.

## Checks and media

Verification stages of jobs that do not deliver code, and the tools that inspect what they render.

| Key | Type | Meaning |
| --- | --- | --- |
| `Capataz:Checks:MaxRepairRounds` | int | Times the findings of a check go back to the worker (default: `3`; `0` = none). A repair worse than the best commit so far is always taken off the branch ([jobs.md](jobs.md#check-stages)). |
| `Capataz:Checks:StageTimeoutSeconds` | int | Longest a verification stage may run (default: `300`). |
| `Capataz:Checks:RenderTimeoutSeconds` | int | Longest the final render may run (default: `1800`). |
| `Capataz:Checks:StillScale` | number | Size of the check stills relative to the video (default: `0.5`). |
| `Capataz:Checks:MaxStills` | int | Most stills rendered for checking (default: `40`). |
| `Capataz:Checks:ContactSheetFrames` | int | Frames put into each contact sheet: a film gets two of them, the rest one (default: `9`). |
| `Capataz:Checks:PromoteWarnings` | string[] | Rules of the HyperFrames `geometry` stage whose warnings block (default: `motion_frozen`, `sweep_static`, `canvas_overflow`, `panel_out_of_canvas`; `[]` = none). |
| `Capataz:Checks:FactualAudit:Enabled` | bool | Looks in a `document` or `general` delivery for facts that no source has and for draft markers (default: `true`). Off, neither is checked: a `TODO` left in the text no longer blocks. Turn it off for made-up content, such as a template or a fictional example. |
| `Capataz:Checks:FactualAudit:Contacts` | string | What an unknown e-mail, site or phone number does: `blocking` (default), `warning` or `off`. |
| `Capataz:Checks:FactualAudit:DatesAndNumbers` | string | The same for dates, times, amounts of money and other figures (default: `warning`). Unless `blocking`, the list of figures not found in the sources is only a note, which no repair reads. |
| `Capataz:Media:FfmpegPath` | string | The ffmpeg program (default: `ffmpeg`, looked up on PATH). |
| `Capataz:Media:FfprobePath` | string | The ffprobe program (default: `ffprobe`, looked up on PATH). |
| `Capataz:Media:MaxFreezeSeconds` | number | Longest frozen picture accepted (default: `3`). |
| `Capataz:Media:MaxBlackSeconds` | number | Longest black picture accepted (default: `1`). |
| `Capataz:Media:LoudnessTargetLufs` | number | Expected loudness of the audio, in LUFS (default: `-16`). A final video more than 3 LU away from it has its sound leveled. |

`FactualAudit` compares, it does not judge: what counts as a source and what it cannot see are in
[kinds.md](kinds.md#stages-of-each-engine). In the measured jobs its warnings on dates and numbers found no real error
([report](M-generalista/relatorio.md)), so think twice before setting `DatesAndNumbers` to `blocking`.

The narration of a repository goes in its `.capataz.json`: `"narration": { "voice": "...", "language": "..." }`, both
optional. They choose the voice, not whether there is one: the plan decides that ([kinds.md](kinds.md#the-flow)). The language defaults to `pt-br`; the voice, to `pf_dora` for Portuguese and `af_heart` otherwise.

## Visual critic

The review of what a delivery looks like, on jobs that render something: a model that accepts images looks at stills.

| Key | Type | Meaning |
| --- | --- | --- |
| `Capataz:VisualCritic:Enabled` | bool | Turns the visual review on (default: `true`). |
| `Capataz:VisualCritic:Provider` | string | `gemini`, `openrouter`, `codex`, `claude`, `anthropic` or an OpenAI-compatible provider (default: `gemini`). |
| `Capataz:VisualCritic:FallbackProvider` | string | Used when the provider cannot serve (default: `claude`). |
| `Capataz:VisualCritic:Model` | string | Model of the review; empty = the provider's default. |
| `Capataz:VisualCritic:MaxImagePx` | int | Largest side of the image sent to the model, in pixels (default: `1568`). |
| `Capataz:VisualCritic:TimeoutSeconds` | int | Longest a visual review may take (default: `120`). |
| `Capataz:OpenRouter:VisionModels` | string[] | OpenRouter models that accept images; empty = no images on OpenRouter. |
| `Capataz:OpenAiCompatible:<name>:VisionModels` | string[] | Models of that provider that accept images; empty = no images on it. |

## Text critic

The review of what a delivery says, on `general` jobs: a model reads the files against the request
([jobs.md](jobs.md#text-critic)). Where those files go, and what happens to one left elsewhere, has no key here: it
follows `outputs` in `.capataz.json` and the request ([kinds.md](kinds.md#where-a-general-job-delivers)). Without the review these jobs end with `unverified: true`.

| Key | Type | Meaning |
| --- | --- | --- |
| `Capataz:TextCritic:Enabled` | bool | Turns the text review on (default: `true`). |
| `Capataz:TextCritic:Provider` | string | `gemini`, `openrouter`, `codex`, `claude`, `ollama`, `dsh`, `anthropic` or an OpenAI-compatible provider (default: `gemini`). |
| `Capataz:TextCritic:FallbackProvider` | string | Used when the provider cannot serve (default: `claude`). |
| `Capataz:TextCritic:Model` | string | Model of the review; empty = the provider's default. |
| `Capataz:TextCritic:MaxInputChars` | int | Most characters of the request, the files and the sources sent to the model; above it, the longest are cut (default: `80000`). |
| `Capataz:TextCritic:TimeoutSeconds` | int | Longest a text review may take (default: `120`). |

## Tools by kind of delivery (`Kinds`)

What the workers of a `motion`, `document` or `general` job may use besides its files. Jobs of code are not affected.

| Key | Type | Meaning |
| --- | --- | --- |
| `Capataz:Kinds:<Motion\|Document\|General>:CommandPolicy` | string | `allowlist`: only the commands listed; `open`: any command (default: `allowlist`). |
| `Capataz:Kinds:<Motion\|Document\|General>:Commands` | string[] | Beginnings of the commands a worker may run; empty = none (the default). |
| `Capataz:Kinds:<Motion\|Document\|General>:McpServers` | string[] | MCP servers a worker may receive, among those the workspace or the job uses; empty = none (the default). |

By default a worker runs nothing: Capataz runs the checks and sends the findings back. To let it measure and list things,
use for example `ffprobe`, `npx hyperframes lint` and `npx remotion compositions`. A listed command is still refused with a
pipe, a redirect, a variable or a path outside the working folder. The list is a guard rail, not a sandbox, and only the
`gemini` worker enforces it by itself: `claude` never runs commands (its CLI also lets through commands that are not on the
list), and the others only read the rule in the prompt.

A server that is not `Trusted` asks you before each use; without an answer in 10 minutes the use is refused and the subtask
goes on. The run that gets one runs no commands, and a worker with network access does not get it. `mcp.skipped` says which
servers were left out and why.

## Web search of the Claude worker

| Key | Type | Meaning |
| --- | --- | --- |
| `Capataz:ClaudeWorker:AllowWebSearch` | bool | Lets `claude` search the web (default: `false`). Only in a conversation or a question, and only when the message asks for it; `WebFetch` stays denied. |

## Speed

| Key | Type | Meaning |
| --- | --- | --- |
| `Capataz:Critic:MaxParallelParts` | int | Parts of a large diff the critic reviews at once (default: `3`). |
| `Capataz:SpeculativeReview` | bool | Runs the critic and the repro check alongside the integration verification instead of after it (default: `true`). |
| `Capataz:ContextPacket:Enabled` | bool | Puts the contents of the files a subtask touches into its prompt (default: `true`). |
| `Capataz:ContextPacket:MaxChars` | int | Maximum characters of the whole context packet (default: `32000`). |
| `Capataz:ContextPacket:MaxFileChars` | int | Maximum characters read from one file of the context packet (default: `12000`). |
| `Capataz:Repair:WarmAttempts` | int | Extra worker rounds in the live worktree of a subtask that does not compile, before the repair ladder; 0 = none (default: `2`). |
| `Capataz:Repair:WarmCompileCheck` | bool | Compiles a subtask in its live worktree to decide on a warm repair round (default: `true`). |
| `Capataz:Repair:WorkerCompileTool` | bool | Gives the worker of a code subtask the tool `capataz_check_compile`, which builds the projects of the files it changed (`dotnet build`, `tsc --noEmit`) elsewhere, without running tests; needs `WorkerQuestions:InjectCapatazMcp` and a worker that takes stdio MCP servers (default: `true`). |
| `Capataz:OpenRouter:FirstTokenTimeoutSeconds` | int | Seconds a call waits for the first token before trying something else (default: `15`). |
| `Capataz:OpenRouter:SseFirstTokenTimeoutSeconds` | int | Seconds a free model called by a CLI (OpenCode) may take to its first token; keep-alives do not count (default: `30`). |
| `Capataz:OpenRouter:SseInterTokenTimeoutSeconds` | int | Seconds the same model may stay silent in the middle of its answer before it is cut and another one tried (default: `18`; `0` = no limit). |
| `Capataz:OpenRouter:FallbackModels` | list | Free models OpenRouter itself may use when the one a CLI asked for does not answer; at most two are sent (default: empty). |
| `Capataz:Gemini:FirstTokenTimeoutSeconds` | int | Seconds a call waits for the first token before trying something else (default: `15`). |
| `Capataz:Hedge:Enabled` | bool | Starts a second model call when the first is slow, and keeps the first good answer (default: `true`). A paid provider (`claude`, `codex`, `dsh`, `anthropic`, `gemini` without `FreeTierOnly`, `openrouter` with a model that is not free) never starts beside a free one. |
| `Capataz:Hedge:AfterSeconds` | int | Seconds without an answer before the second call starts (default: `7`). |
| `Capataz:Swarm:Mode` | string | `off`: the plan runs as the lead wrote it. `on`: the lead gets the central files of the repository, and subtasks whose files always change together run one after the other. `auto`: the same, and a plan that gains little from the split runs in sequence (default: `off`). See "Split of the plan" in [jobs.md](jobs.md). |
| `Capataz:Swarm:MaxImplementers` | int | Most subtasks of one job that run at the same time, with `Mode` `auto` or `on` (default: `4`). |
| `Capataz:Swarm:Approval` | string | Team plan approval: `automatic` (default) or `staged` to wait for review before execution. |
| `Capataz:Swarm:MaxMembers` | int | Most members per team (default: `8`). |
| `Capataz:Swarm:MemberMaxDepth` | int | Member delegation depth (default: `0`, disabled). |
| `Capataz:Swarm:SlashCommand` | bool | Enables `/team` in interactive sessions (default: `true`). |
| `Capataz:Swarm:MailboxEnabled` | bool | Enables direct messages between members (default: `false`). |
| `Capataz:Swarm:MaxReviewRounds` | int | Most review rounds before escalation for human input (default: `3`). |
| `Capataz:Team:Profiles` | map | Named `seed` or `captain` profiles (`{}` by default). Each profile defines `name`, `mode`, optional `approval`, `members`, `seedTasks` and opt-in `qualityGates`. Members inherit worker/model/effort/fallback from the lead snapshot. |
| `Capataz:Team:ToolPolicies` | map | Per-role `allowedTools` and `deniedTools` (`{}` by default). Member allow lists intersect role allow lists; denials take precedence. |

| `Capataz:Swarm:Explorers` | int | With `Mode` `auto` or `on`, how many read-only explorers look at the repository at the same time before the lead plans, each for one thing (default: `3`; 1 to 8, `0` = none). Also the most that explore for a plan that only had exploration, in any mode. |
| `Capataz:Swarm:MinSpeedup` | number | With `Mode` `auto`, the least the split must gain: the work of all the subtasks divided by their longest chain (default: `1.5`). |
| `Capataz:Swarm:MaxAmendments` | int | With `Mode` `auto` or `on`, how many times the plan may change while the job runs (default: `3`; `0` = never). See "Plan that changes" in [jobs.md](jobs.md). |
| `Capataz:Swarm:MaxAddedSubtasks` | int | The most subtasks those changes add to a job, all together (default: `8`). |
| `Capataz:Swarm:OutOfScope` | string | When a subtask changes files it had not declared: `warn` only tells it; `replan` makes the subtasks that did not start yet, and have those files or write the same resource, wait for its work (default: `warn`). See "Plan that changes" in [jobs.md](jobs.md). |
| `Capataz:Swarm:PartialDelivery` | bool | Delivers the subtasks that succeeded when others failed: the job ends as partial, is never merged on its own and can be resumed (default: `false`). See "Failed subtask" in [jobs.md](jobs.md). |
| `Capataz:Lead:LexicalSingleShot` | bool | Plans in one call without tools, with the files a lexical search of the request points to (default: `false`). |
| `Capataz:Lead:WebResearch` | bool | Web research with Gemini Google Search before planning (default: `false`). It only runs when the request asks for it and the Gemini search (`Lead:GeminiGoogleSearch`) is on. |
| `Capataz:Lead:GeminiGoogleSearch` | bool | Google Search for the Gemini lead (default: `true`; off in `base.json`). The pre-plan research of `Lead:WebResearch` also needs it on, and only runs when the request asks for it. |

Repositories can supply `team.profiles` and `team.toolPolicies` in `.capataz.json`.
A repository profile overrides the global mode, approval, seed tasks and quality-gate switch;
members merge by ID, retaining unspecified global member fields. Repository role policies override global policies for the same role.

## Anthropic API

The `anthropic` provider is Claude billed per token to an API key; `claude` is the subscription and never uses the key. It is
off by default and works only in the roles where it is chosen: as a worker, an automatic choice takes it only when it is in
`Router:Order`. The settings screen (Providers) has its switch, key and limits.

| Key | Type | Description |
| --- | --- | --- |
| `Capataz:Anthropic:Enabled` | bool | Lets the Anthropic API be used where it is chosen (default: `false`). |
| `Capataz:Anthropic:ApiKeyVariable` | string | Environment variable of the key (default: `CAPATAZ_ANTHROPIC_API_KEY`). It is not `ANTHROPIC_API_KEY` because Claude Code would bill to that one outside Capataz too. |
| `Capataz:Anthropic:MonthlyLimitUsd` | number | What the key may spend per calendar month, UTC (default: `10`); null = no limit. |
| `Capataz:Anthropic:MaxRunUsd` | number | What one code run may spend (default: `2`); null = up to the monthly limit. |
| `Capataz:Anthropic:Model` | string | Model for plans, reviews and code (default: `claude-opus-5-6`). |
| `Capataz:Anthropic:TextModel` | string | Model for the router, titles, memory and instructions; empty = `Model`. |

Each call holds the most it can cost before it starts and settles for its real cost, so calls in parallel share what is left.
A call that does not fit is not sent. A code run is stopped by the CLI after the request that reaches its cap, so it can pass
the cap by up to one request. The total is Capataz's own count at list prices, in `anthropic-spend.json` in the data folder:
it does not see other uses of the same key. For a hard limit, also set one in the Claude Console.

## Free-tier routing (Free-First)

Capataz prefers free APIs (OpenRouter `:free`, Gemini AI Studio free tier) for simple tasks and shifts medium tasks to the
free pool when subscriptions approach their reserve. Free workers are tracked in RPM/TPM/RPD and exposed via
`GET /free/usage`, `GET /budget` (`FreeQuotas`) and `capataz doctor` ("Free API Quotas").

| Key | Type | Meaning |
| --- | --- | --- |
| `Capataz:Gemini:FreeTierOnly` | bool | Hard guardrail: when `true`, only `FreeModels` are sent to the Gemini REST API (never bills accidentally). `capataz doctor` warns when Gemini is enabled and this is off. |
| `Capataz:Gemini:FreeModels` | string[] | Free models allowed under the guardrail (default: `gemini-4-hydrogen`, `gemini-3.8-flash`, `gemini-3.6-flash`, `gemini-3.5-flash-lite`, `gemma-4`). Gemma models are filtered out of the worker entry. |
| `Capataz:Gemini:ChatModel` | string | Worker model for a conversation (chat) that asks for none (default: `gemini-3.5-flash-lite`); empty = the same as `Model`. |
| `Capataz:Gemini:ModelRotation` | bool | When a model fails for a reason that is not the account's, the worker tries the next one in the list (default: `true`). |
| `Capataz:Gemini:RotationModels` | string[] | Models of the rotation, in order; empty = `FreeModels` without the Gemma models. |
| `Capataz:Gemini:FirstAnswerSeconds` | int | Seconds a streaming call waits for the first answer when there is another model to try (default: `45`). |
| `Capataz:Gemini:FreeLimits` | object | Per-model free-tier limits: `RequestsPerMinute`, `TokensPerMinute`, `RequestsPerDay`. |
| `Capataz:OpenRouter:MaxRequestsPerMinute` | int | Requests per minute to the free models of the account, all of them together (default: `20`, OpenRouter's own limit). |
| `Capataz:FreeCalls:CollectTelemetry` | bool | On in the base configuration. Keeps recording when enforcement is disabled, to measure a control period. Enforcement always records reservations. |
| `Capataz:FreeCalls:Enabled` | bool | Enabled in config/base.json. Each job has a cap per quota day (00:00 Los Angeles for Gemini, 00:00 UTC for the others): resuming it on the same day gives no calls back, and the cap is set again on the next day. At the cap, or on a 429, the work goes to the next free model or free worker, never to a paid one; with none left the job pauses, and the reason says when the first of them is back. It does not resume by itself. |
| `Capataz:FreeCalls:ReservePercent` | int | Percent to keep, 0–100. Default 80. The initial spendable balance is rounded down per OpenRouter account or Gemini model. |
| `Capataz:FreeCalls:UnknownLimit` | int | When the daily balance is unknown, at most 3 calls per logical task and quota day across free routes by default. |
| `Capataz:OpenRouter:DailyFreeLimit` | int | Daily free-request allowance for the OpenRouter account (default 50 RPD, set 1,000 for an eligible funded account). |
| `Capataz:OpenRouter:SyncKeyEndpoint` | bool | Sync used/remaining quota from the OpenRouter `/key` endpoint. |

Parallel work stays inside the per-minute limits:

- A request takes its slot when it is sent, not when it is answered, so parallel subtasks cannot all take the last one.
- Gemini has a window per model; when one is full the worker moves to the next model, and waits only when all are full.
  A model that did not answer in time is left out of every run for 90 seconds.
- OpenRouter has one window for the whole account. OpenCode calls it through a local address of Capataz
  (`OpenRouterGateway`, on 127.0.0.1), which counts each request and holds the ones over the limit until there is room.
- OpenCode cuts every answer, thinking included, at 32 thousand tokens. For its own free models Capataz raises that to 128 thousand (the
  model's limit still applies), unless `OPENCODE_EXPERIMENTAL_OUTPUT_TOKEN_MAX` is set. An answer cut anyway goes on in the same session, up to twice.
- Parallel OpenCode runs start on different models of `OpenCode.Models`, the least busy first. A run alone starts on the
  first of the list. `openrouter/openrouter/free` draws any free model, some too small for code, so it is only used when no
  other of the list can be. The OpenCode Zen models (`opencode/...`) have limits of their own, which Capataz does not know: a
  refusal there moves the run to another model. When all of them refuse, they are tried again 15 minutes later: that allowance is a window
  that slides, not a day, and it may stay closed for hours. They do not all close together: list several in `OpenCode.Models`, so that a job
  goes on with the ones still open. Workers that call one same model by another way (two ACP agents of OpenCode, for instance) should
  share a `Capataz:Workers:<name>:QuotaSource`, or a job out of quota on one goes to the other and fails there too. Give `opencode` as
  the source only when `OpenCode.Models` has nothing but that model: otherwise its refusal also stops the models that still answer.

## Providers OpenAI-compatíveis

Providers que falam a API `chat/completions` da OpenAI (Cerebras, Groq e outros) são declarados por nome em
`Capataz:OpenAiCompatible:<nome>`. Servem às chamadas de texto (roteador, títulos, memória e instruções do workspace),
não a lead ou crítico; para código, só pelo worker `free-http` ([abaixo](#http-worker-for-free-models-freehttp)). `cerebras`, `groq` e `nvidia` vêm de fábrica, desligados; só falta a chave na variável, que pode ser colada na tela de provedores.

| Campo | Padrão | Significado |
| --- | --- | --- |
| `Enabled` | `false` | Liga o provider. Sem a chave em `ApiKeyVariable`, ele fica indisponível. |
| `BaseUrl` | do preset | Base da API; o pedido vai a `{BaseUrl}/chat/completions`. |
| `ApiKeyVariable` | do preset | Variável de ambiente com a chave (`Authorization: Bearer`). |
| `Models` | do preset | Tentados em ordem: 404, 429 e 5xx passam ao próximo. |
| `RouterModel` | primeiro de `Models` | Modelo pedido pelo roteador. |
| `MaxRequestsPerMinute` | `30` | Limite local de pedidos por minuto (janela de 1 min). |
| `DailyRequestLimit` | do preset | Limite local de pedidos por dia, somados todos os modelos; o dia vira em UTC. Vazio = sem limite diário conhecido. |
| `TimeoutSeconds` | `30` | Tempo de cada tentativa; também o prazo das chamadas de título e memória. |
| `MaxContextTokens` | do preset | Prompt estimado (caracteres / 4) acima disso não é enviado. Vazio = sem limite. |
| `SchemaMode` | `json_schema` | `json_object` põe o schema no prompt, para modelos sem `json_schema`. |

Presets: `cerebras` (`https://api.cerebras.ai/v1`, `CEREBRAS_API_KEY`, `gpt-oss-120b`, 30 por minuto, contexto de 8192, sem
limite diário), `groq` (`https://api.groq.com/openai/v1`, `GROQ_API_KEY`, `openai/gpt-oss-20b`, 10 por minuto, 100 por dia) e
`nvidia` (NVIDIA NIM: `https://integrate.api.nvidia.com/v1`, `NVIDIA_API_KEY`, `nvidia/nemotron-3.5-lightning-30b-a3b`, 40 por
minuto, 10.000 por dia, `json_object`). Os limites são os publicados em 28/12/2026 e variam por conta, plano e modelo: ajuste-os
aos da sua. Um pedido acima deles não é enviado, e um 429 com `Retry-After` deixa o modelo de fora por esse tempo. Os campos do
preset são sobrepostos pela configuração. Um provider novo é uma entrada nova com `BaseUrl`, `ApiKeyVariable` e `Models`.

Mistral, SambaNova, Cloudflare Workers AI e Cohere funcionam só por configuração, sem preset. O nome da entrada e o da
variável são livres; no endereço da Cloudflare, troque `<account-id>` pelo id da sua conta:

```json
{
  "Capataz": {
    "OpenAiCompatible": {
      "mistral": {
        "Enabled": true,
        "BaseUrl": "https://api.mistral.ai/v1",
        "ApiKeyVariable": "MISTRAL_API_KEY",
        "Models": ["mistral-small-latest"]
      },
      "sambanova": {
        "Enabled": true,
        "BaseUrl": "https://api.sambanova.ai/v1",
        "ApiKeyVariable": "SAMBANOVA_API_KEY",
        "Models": ["gpt-oss-120b"]
      },
      "cloudflare": {
        "Enabled": true,
        "BaseUrl": "https://api.cloudflare.com/client/v4/accounts/<account-id>/ai/v1",
        "ApiKeyVariable": "CLOUDFLARE_API_TOKEN",
        "Models": ["@cf/openai/gpt-oss-20b"]
      },
      "cohere": {
        "Enabled": true,
        "BaseUrl": "https://api.cohere.ai/compatibility/v1",
        "ApiKeyVariable": "COHERE_API_KEY",
        "Models": ["command-a-plus-05-2026"]
      }
    }
  }
}
```

Se o provider recusar o pedido por causa do schema, use `"SchemaMode": "json_object"`. Informe `MaxRequestsPerMinute` e
`DailyRequestLimit` com os limites do seu plano.

Exemplo: Cerebras na frente do roteador, com o Gemini de reserva (a variável `CEREBRAS_API_KEY` definida):

```json
{
  "Capataz": {
    "OpenAiCompatible": { "cerebras": { "Enabled": true } },
    "Router": { "Providers": ["cerebras", "gemini"] }
  }
}
```

A resposta é gratuita para o custo registrado (0). Os mesmos nomes valem em `Memory:Providers`.

### Free-Tier Stacking

Cada provider gratuito tem um limite próprio, então vale somar vários e dar a cada um o trabalho que cabe no seu. Nenhum
vem ligado; os limites abaixo mudam por conta e modelo, confira os da sua.

| Provider | Uso indicado | Por quê |
| --- | --- | --- |
| Groq | Triagem e roteador (`Router:Providers`), títulos | Resposta rápida; o limite diário do preset (100) é pequeno para código |
| Cerebras | Títulos, roteador e microedições de poucos arquivos pelo `free-http` | Resposta rápida; o contexto de 8192 do preset não comporta tarefa grande |
| NVIDIA NIM | Reserva de código no `free-http` | Limite diário folgado |
| Mistral | Reserva de código no `free-http` | Declarado por configuração (exemplo acima). No plano gratuito, os pedidos podem ser usados para treino: não use em repositório privado sem concordar com isso |
| OpenRouter | Base dos workers de código | 20 pedidos por minuto e 50 por dia nos modelos `:free`; com US$ 10 ou mais em créditos já comprados, 1.000 por dia. Ajuste `OpenRouter:DailyFreeLimit` |

Fontes: [limites do OpenRouter](https://openrouter.ai/docs/api_reference/limits.md) e
[plano gratuito da Mistral](https://help.mistral.ai/en/articles/455206-how-can-i-try-the-api-for-free-with-the-experiment-plan),
lidas em 30/12/2026.

Exemplo: Groq na triagem, e código no OpenRouter com a NVIDIA de reserva:

```json
{
  "Capataz": {
    "OpenAiCompatible": { "groq": { "Enabled": true }, "nvidia": { "Enabled": true } },
    "Router": { "Providers": ["groq", "gemini"] },
    "FreeHttp": {
      "Enabled": true,
      "Models": [
        "openrouter/nvidia/nemotron-3-ultra-550b-a55b:free",
        "nvidia/nvidia/nemotron-3.5-lightning-30b-a3b",
        "openrouter/openrouter/free"
      ]
    }
  }
}
```

## HTTP worker for free models (`FreeHttp`)

The worker `free-http` calls the free models straight through their `chat/completions` API and runs their tools inside the
worktree, without a CLI in the middle. It is an alternative to `opencode`, off by default; both can be on. When a model is
limited (429), silent, failing or gone (404, then left out for 24 hours), the next one goes on with the same conversation.

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `false` | Turns the worker on. It is only offered while one of `Models` can be called |
| `Models` | three of OpenRouter | Tried in order, each as `provider/model`: `openrouter` or a name of `OpenAiCompatible`. The provider must be enabled and have its key. Of OpenRouter, only free models are called |
| `TimeoutSeconds` | `900` | Limit of a run that asks for none |
| `MaxTurns` | `50` | Answers a run may ask of the models; at the limit its changes are kept and the verification decides |
| `FirstTokenTimeoutSeconds` | `30` | Silence before the answer starts that moves to the next model |
| `InterTokenTimeoutSeconds` | `15` | The same in the middle of the answer |
| `MaxContextTokens` | `128000` | Close to it, the oldest tool results leave the conversation |
| `HarnessProfile` | `compact-anchored` | `compact-anchored`: edits by line number with a check of the line (`42:a3`; the number alone is enough until the run changes the file) or by exact text, compiles after each round of edits and does not let the run end on a broken build without a try to fix it. `frontier`: edits by exact text and compiles only when the model asks |
| `FrontierFamilies` | empty | Model families (`openai`, `google`, `qwen`...) that always get `frontier` |

**With `FreeCalls:Enabled` on (the base configuration), the caps of that section come first.** Each answer of a model is one
call: on a 50-a-day OpenRouter account with 80% kept in reserve, a job gets at most 10, and a provider without a known daily
limit (the `cerebras` preset) gets `FreeCalls:UnknownLimit` (3) per subtask, both per quota day. At the cap, or on a 429, this
worker moves to the next model: a 429 leaves that model out for the rest of the run, and the cap leaves out every model of the
provider. With none left, the subtask goes to another free worker with the work done so far, and only without one the job
pauses. A change usually needs more answers than the cap allows: before you rely on this worker, lower `ReservePercent`, set `DailyRequestLimit`, or turn
`FreeCalls:Enabled` off, knowing that this lets jobs spend more of your allowance.

Its tools read, search, edit and create files of the worktree and compile what changed. There is no shell and no network, the
files of git cannot be changed, and it takes no MCP servers.

## Repository memory (`Memory`)

Settings under `Capataz:Memory`. See [memory.md](memory.md) for how the memory works.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Turns learning from jobs and giving memory to jobs on or off |
| `Providers` | empty | Ordered providers that write the lessons, the project instructions and the thread titles; empty falls back to `UseOpenRouter` / `UseOllama` |
| `MaxItems` | `3` | Most memories put into one prompt |
| `MaxChars` | `2000` | Most characters of memory put into one prompt |
| `TtlDays` | `60` | Validity of a memory, renewed when it is confirmed |
| `HoldoutPercent` | `0` | Percentage of jobs left without memory, for comparison |
| `LocalOnlyRepos` | empty | Repositories (full path or folder name) whose lessons and project instructions only `ollama` may write; see [privacy.md](privacy.md) |

## Code privacy (`Privacy`)

Settings under `Capataz:Privacy`: which providers the content of a repository may go to. See
[privacy.md](privacy.md#limiting-where-a-repository-may-go) for the levels and what is known of each provider.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Default` | `any` | Level of the repositories not listed below: `any`, `no-training` or `local` |
| `LocalOnlyRepos` | empty | Repositories (full path, a folder that contains them, or folder name) whose content never goes to a provider outside this machine |
| `NoTrainingRepos` | empty | Repositories, as above, that only go to providers that do not train on them |
| `NoTrainingProviders` | empty | Providers, or `provider/model`, you state do not train on your content |
| `LocalProviders` | empty | Providers, or `provider/model`, you state run only on this machine |

`Memory:LocalOnlyRepos` still works, and covers only the lessons and the project instructions.

## Other sessions of the project (`Sessions`)

Settings under `Capataz:Sessions`. See [memory.md](memory.md#other-sessions-of-the-project) for what a job is told.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Board` | `true` | Lists in the prompts the jobs running on the same repository and the ones that finished recently |
| `RecentHours` | `72` | How many hours a finished job stays in the list; `0` = only the running ones |
| `MaxChars` | `1500` | Most characters of the list in one prompt; above it the oldest finished jobs leave first |

## Provider keys of workers (`KeepVariables`)

Agent processes (workers, and the leads and completions that run a CLI) do not inherit the API keys of AI providers from
the server's environment: `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN`, `OPENAI_API_KEY`, `CODEX_API_KEY`,
`GEMINI_API_KEY`, `GOOGLE_API_KEY`, `OPENROUTER_API_KEY`, `DEEPSEEK_API_KEY`, `CEREBRAS_API_KEY`, `GROQ_API_KEY`,
`CAPATAZ_TOKEN`, plus the key variables configured for Anthropic, Gemini, OpenRouter, dsh, the `OpenAiCompatible` providers and the
usage meters. Each built-in worker keeps the key it needs (`codex`: `OPENAI_API_KEY` and `CODEX_API_KEY`; `dsh` and
`opencode`: their own; `opencode` needs `OPENROUTER_API_KEY` only for `openrouter/...` models). The project's variables (`GITHUB_TOKEN`, `DB_PASSWORD`...) stay, and setup, check and git
commands are not changed. Every agent process also gets `CAPATAZ_WORKER=1`.

A worker you declare yourself that reads one of these keys from the environment must list it:

| Key | Default | Meaning |
| --- | --- | --- |
| `Capataz:Workers:<name>:Command:KeepVariables` | `[]` | Provider keys this CLI may inherit. |
| `Capataz:AcpWorkers:<name>:Vision` | `false` | The model of this agent takes images, so it can be the visual critic (`VisualCritic:Provider`). |
| `Capataz:AcpWorkers:<name>:SilenceTimeoutSeconds` | `0` | Seconds this agent may send nothing before it is stopped; one that had not started to work gets one more try. 0 = no limit. |
| `Capataz:AcpWorkers:<name>:KeepVariables` | `[]` | Provider keys this agent may inherit. A value set in its `Environment` is passed anyway. |

```json
{
  "Capataz": {
    "AcpWorkers": {
      "my-agent": { "Executable": "my-agent", "Arguments": ["acp"], "KeepVariables": ["OPENAI_API_KEY"] }
    }
  }
}
```

These two settings exist only in the configuration file: the workers screen of the Web UI has no editor for them.

## Usage meters

A usage meter shows the usage or balance of any other provider as an icon in the sidebar and a row in the statistics
screen. It only displays: it never runs tasks and never changes routing. Meters live under `Capataz:Usage:Meters:<name>`
(use `[a-z0-9-]` for the name; the entry id is `meter-<name>`). Create them in Settings > "Limites e cotas" >
"Medidores próprios" (the "Testar" button reads once without saving) or in your machine configuration file.

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | `false` hides the meter and stops reading it. |
| `Name` | the key | Display name. |
| `Short` | first 8 characters of the name | Label under the icon. |
| `Color` | `#8a8f98` | Icon color, `#rrggbb`. |
| `Source` | `http` | `http` or `command`. |
| `Url` | | `http` only. GET address; must be `https`, or `http` on loopback. Redirects are not followed, body up to 1 MB. |
| `ApiKeyVariable` | | `http` only. Name of the environment variable that holds the key (never the key itself). If set and the variable is missing, no request is made. Empty sends no key. |
| `KeyHeader` | `Authorization` | `http` only. Header that carries the key. |
| `KeyPrefix` | `Bearer ` | `http` only. Text before the key in the header. |
| `UsedPercentPath` | | `http` only. Field with the used percentage, 0 to 100. |
| `UsedPath` | | `http` only. Field with the amount used. |
| `LimitPath` | | `http` only. Field with the limit. |
| `Limit` | | `http` only. Fixed limit, used when `LimitPath` gives nothing. |
| `RemainingPath` | | `http` only. Field with the amount remaining. |
| `ResetsAtPath` | | `http` only. Field with the reset time: ISO 8601, or Unix seconds or milliseconds. |
| `WindowLabel` | `Uso` | `http` only. Label of the percentage window. |
| `Currency` | empty | `http` only. ISO code of the balance (`USD`, `CNY`); empty shows a plain number. |
| `Executable` | | `command` only. Program to run. |
| `Arguments` | `[]` | `command` only. Its arguments, one per item (no shell parsing). |
| `RefreshSeconds` | `300` | Seconds between reads; values below 60 count as 60. |
| `TimeoutSeconds` | `30` | Time limit of one read, clamped to 1..120. |

A field path is a list of segments separated by dots; a number is an array index (`balance_infos.0.total_balance`). Values
may be JSON numbers or numeric strings (`"3.50"`). The percentage is computed from the first that works:
`UsedPercentPath`; used and limit; remaining and limit; used and remaining (limit = their sum). Without a valid limit,
the remaining value is shown as balance "Saldo", else the used value as "Gasto". If no field is found, or the server
does not answer 2xx, the meter shows an error.

API example, for a response like `{ "data": { "usage": 12.4, "limit": 50 } }` (shows 24.8% used):

```json
{
  "Capataz": {
    "Usage": {
      "Meters": {
        "example-api": {
          "Name": "Example API",
          "Short": "Example",
          "Color": "#2f855a",
          "Source": "http",
          "Url": "https://api.example.com/v1/usage",
          "ApiKeyVariable": "EXAMPLE_API_KEY",
          "UsedPath": "data.usage",
          "LimitPath": "data.limit",
          "WindowLabel": "Month"
        }
      }
    }
  }
}
```

Command example (the program runs without a model or shell):

```json
{
  "Capataz": {
    "Usage": {
      "Meters": {
        "example-cli": {
          "Name": "Example CLI",
          "Source": "command",
          "Executable": "node",
          "Arguments": ["C:/tools/my-usage.mjs"],
          "RefreshSeconds": 600
        }
      }
    }
  }
}
```

The command must exit with code 0 and print one JSON object to stdout (up to 1 MB); a non-zero exit or a timeout is an
error. Every field is optional, but at least one of `windows`, `balance` or `error` must be present:

```json
{
  "windows": [{ "label": "Semana", "usedPercent": 42, "resetsAt": "2026-12-20T00:00:00Z" }],
  "balance": { "amount": 3.5, "currency": "USD" },
  "error": null
}
```

A failed read keeps the previous windows and balance and shows the error.

## MCP servers (`McpServers`)

The servers a job may use: those chosen for the message, else those of its project.

| Setting | Default | Meaning |
| --- | --- | --- |
| `ReadTools` | empty | Exact names of the tools that only read. They run without asking. Wildcards are ignored. |
| `Trusted` | `false` | In a job that changes files, every tool of the server runs without asking. Only for a server that cannot do harm. It gives nothing to a chat or a question. |

```json
"McpServers": {
  "mail": { "Type": "http", "Url": "https://mail.example.com/mcp", "ReadTools": ["list_mail", "read_mail"] },
  "docs": { "Type": "http", "Url": "https://docs.example.com/mcp", "Trusted": true }
}
```

**A chat, or a question about a folder, only reads.** It gets the `ReadTools` of each server and nothing else, also when the
server is `Trusted`, and never asks you for more. In the example, `docs` has no `ReadTools`, so a chat cannot use it.

- Only `claude` and `anthropic` receive servers here, because Capataz can restrict their tools.
- A server chosen for the message that cannot be used (another worker, no `ReadTools`, or not answering) ends the request with
  the reason. One that only comes from the project is left out, and the job records `mcp.skipped`.
- A run that had MCP servers is never repeated by another worker, because it could do the same action twice.

**A video, document or general job** gets the servers listed in its `Kinds:<kind>:McpServers`
([above](#tools-by-kind-of-delivery-kinds)). A code job gets none of this catalog.

- `claude` and `anthropic` ask you in the Web UI before a tool that is neither in `ReadTools` nor of a `Trusted` server. A
  request without an answer in 10 minutes is refused. So is an input of more than 20,000 characters.
- `agy-*` and the workers of `AcpWorkers` cannot ask, so they receive trusted servers only. The others receive none.
  The job records `mcp.skipped` when a server was left out.
- The whole input of each request is kept in the job's history, in the local database.

## Repository standards, hooks, GitHub loop, browser checks, sandbox and A2A

All of these are off by default.

| Key | Default | Meaning |
| --- | --- | --- |
| `Capataz:RepoStandards:Enabled` | `false` | Puts the repository guide (`AGENTS.md`, else `CLAUDE.md`) and the catalog of `.agents/skills/*/SKILL.md` into the prompts of the jobs (not of questions). Read from the repository, never from a worktree. |
| `Capataz:RepoStandards:MaxGuideChars` | `12000` | Characters of the guide put into a prompt. |
| `Capataz:RepoStandards:MaxSkills` | `40` | Skills listed in the catalog. |
| `Capataz:RepoStandards:MaxSkillBodyChars` | `20000` | Characters read from the body of one skill. |
| `Capataz:RepoStandards:MaxInjectedSkills` | `2` | Skills whose body is also injected because the request names them or shares at least two meaningful words with their description. |
| `Capataz:Hooks:Enabled` | `false` | Runs the `hooks` of `.capataz.json`. |
| `Capataz:Hooks:DefaultTimeoutSeconds` | `120` | Time limit of a hook without `timeoutSeconds`. |
| `Capataz:GitHubLoop:Enabled` | `false` | Follows pull requests and issues ([jobs.md](jobs.md#pull-requests-and-the-github-loop)). |
| `Capataz:GitHubLoop:PollIntervalSeconds` | `300` | Seconds between two readings (at least 30). |
| `Capataz:GitHubLoop:MaxRounds` | `3` | Correction rounds of one pull request. |
| `Capataz:GitHubLoop:WatchLabels` | `[]` | Labels that make an issue be picked up. |
| `Capataz:GitHubLoop:Repositories` | `[]` | Local paths of the repositories whose issues are read. |
| `Capataz:GitHubLoop:OpenPullRequests` | `false` | Opens a pull request for the jobs started from issues. |
| `Capataz:BrowserChecks:Enabled` | `false` | Runs the `browser` stage ([kinds.md](kinds.md#browser-stage)). |
| `Capataz:BrowserChecks:Executable` | unset | Browser program; unset looks for Edge or Chrome. |
| `Capataz:BrowserChecks:StartTimeoutSeconds` | `60` | Wait for the preview server to answer. |
| `Capataz:BrowserChecks:PageTimeoutSeconds` | `20` | Wait for one page to load. |
| `Capataz:BrowserChecks:VisualCritic` | `false` | Sends the screenshots to the visual critic. |
| `Capataz:BrowserChecks:FailOnConsoleError` | `false` | A console error or uncaught exception fails the delivery, which goes to repair. |
| `Capataz:BrowserChecks:FailOnHttp5xx` | `false` | A response with status 500 or more fails the delivery, which goes to repair. |
| `Capataz:Sandbox:Mode` | `off` | `off` or `os` ([orchestration.md](orchestration.md#worker-isolation)). |
| `Capataz:Sandbox:WritablePaths` | `~/.dsh`, `~/.copilot`, `~/.gemini`, `~/.antigravity` | Folders writable besides the worktree (Linux). |
| `Capataz:Sandbox:HiddenPaths` | `~/.ssh`, `~/.aws`, `~/.azure`, `~/.gnupg`, `~/.kube`, `~/.docker` | Folders hidden from the worker (Linux). |
| `Capataz:Sandbox:Network` | `true` | Off cuts the network of the worker (Linux only; elsewhere the run fails). |
| `Capataz:Sandbox:KeepVariables` | `[]` | Secret variables the worker inherits anyway. |
| `Capataz:A2A:Enabled` | `false` | Serves the A2A endpoints ([api.md](api.md#agent2agent-a2a)). Takes effect after a server restart. |
| `Capataz:A2A:PublicUrl` | unset | Address written in the agent card; unset uses the address of the request. |

### Repository fields (`.capataz.json`)

| Field | Meaning |
| --- | --- |
| `hooks` | `{ preVerify, postMerge, onFailure }`, each a list of `{ command, args?, timeoutSeconds? }`: a program and its arguments, run without a shell, in order, stopping at the first that fails. |
| `privacy` | `{ level?, providers? }`: who may receive the content of this repository. It only tightens `Capataz:Privacy`. See [privacy.md](privacy.md#limiting-where-a-repository-may-go). |
| `environment` | Variables of each worktree, with a port, a database name and a cache of its own. See below. |
| `teardownCommand` | Run in the worktree before it goes away (60 s at most), to undo what its setup or its tests made outside it, such as a database. A failure is only logged. |
| `exclusiveResources` | `{ "name": ["glob", ...] }`: what only one subtask at a time may use, and the files whose change uses it. See below. |
| `previewCommand` | Starts the preview of the delivery (run by the shell). `{port}` becomes a free port. |
| `previewUrl` | Address of the preview, on this machine only. `{port}` as above. |
| `visualChecks` | `[{ path?, width?, height?, name? }]` (defaults `/`, 1280, 800): pages to open, at most 10. Without it, `previewUrl` itself. |

```json
{
  "hooks": {
    "preVerify": [{ "command": "dotnet", "args": ["format", "--verify-no-changes"], "timeoutSeconds": 180 }],
    "onFailure": [{ "command": "pwsh", "args": ["-File", "scripts/notify.ps1"] }]
  },
  "previewCommand": "npm run dev -- --port {port}",
  "previewUrl": "http://localhost:{port}/",
  "visualChecks": [{ "path": "/", "name": "home" }, { "path": "/settings", "width": 390, "height": 844 }]
}
```

**Two copies at the same time (`environment`).** Subtasks, repairs and verifications of a repository run side by side, each in
its worktree. Tests that start a service need values no other copy has:

```json
{
  "environment": { "PORT": "{port}", "ADMIN_PORT": "{port:admin}", "DATABASE_URL": "postgres://localhost/app_{id}", "CACHE_DIR": "{cache}" },
  "setupCommand": "npm run db:create",
  "beforeVerifyCommand": "npm run db:create",
  "teardownCommand": "npm run db:drop"
}
```

- `{port}` is a free port between 20000 and 29999, kept for the worktree while it is in use; `{port:name}` gives more than one.
- `{id}` is a name only that worktree has (`w` and 10 letters or digits). A slot of the verification pool keeps the same one.
- `{cache}` is an empty folder inside the worktree that git does not see.

Every command run in the worktree gets them: setup, the worker and its commands, verification, fix command and preview. A worker whose process
serves several folders (`codex` through its app server, some ACP agents) cannot get them that way; every worker also reads the
values in its prompt. Two things are not covered: a program outside Capataz may take the port first, and a program that ignores
the variable still uses its fixed port. Keys and addresses of AI providers, `PATH` and what starts with `CAPATAZ` or `GIT_` may
not be set here: the task fails and says so.

**One at a time (`exclusiveResources`).** For what cannot be copied: a staging server, a device, an account.

```json
{ "exclusiveResources": { "staging": ["tests/e2e/**"], "central config": ["config/**", "src/settings.ts"] } }
```

Two subtasks of a plan that declare files of the same resource run one after the other, as happens with migrations and
lockfiles without any configuration. Over every job of the repository, a subtask also waits until nobody uses the resource
(`swarm.notice`, kind `resource_busy`). It gives the resource back when its run ends, also when its worker fell, while it waits for
quota, and, if it hangs, after twice the time limit of a subtask plus 10 minutes. The reservation covers the worker and the repair of the
subtask, not the final verification of the job.

The hooks, `environment`, `exclusiveResources`, `previewCommand` and `previewUrl` are read from the repository itself, never from a worktree: a worker can edit
the copy there. `preVerify` runs in the verification worktree before the test command, and a failure fails the
verification without running it. `postMerge` and `onFailure` run in the repository after the merge or the failure of a
job; they only write `hook.finished` and never change the result.

Every hook gets `CAPATAZ_HOOK` and `CAPATAZ_REPO` in its environment; `postMerge` and `onFailure` also get `CAPATAZ_JOB_ID`,
`CAPATAZ_BRANCH` (when the job has one) and, after a merge, `CAPATAZ_COMMIT`. The last event handled is kept in
`<DataDirectory>/hooks-cursor.json`: what happened up to 24 hours before a restart still runs, and a hook the server was
running when it stopped runs again, so write them to tolerate a repetition.
