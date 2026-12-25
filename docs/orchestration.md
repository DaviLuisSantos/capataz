# Orchestration details

Cited issues, lead input, guard and repair, desktop app, source layout, race, worker isolation and duel mode, moved from the README.

## Cited issues

When a request cites GitHub issues (`#64`), or a follow-up cites none and the previous request did, Capataz reads
them with `gh issue view` (up to 10, 20 s each) when the job is created and hands the text to the router, the lead and
the workers, because not every worker has a shell or network access. An issue that cannot be read is reported in that
text and does not stop the job. Follow-ups that refer to issues without numbers rely on the conversation context.

A plan may also cite issues the request did not name (for example "resolve the issues of this repository"). Before the
subtasks run, the text of the issues each subtask's title or description cites is appended to its description, so the
worker reads the requirement itself and not only the lead's paraphrase.

The lead is asked to keep every requirement and its conditions (order, "never", limits) in the description and in the
acceptance criterion with a test that would fail, to cover every public entry point of a changed behaviour and to give
user-supplied hooks a time limit. The worker is asked to check each requirement before finishing, to document only what
the code does, and to report `partial` otherwise. These are instructions: no step reviews the diff.

## What the lead receives

The lead explores a throwaway checkout of the job's base commit, and receives the quota and history of the workers it
may use. When Capataz chose the workers (the request named none), a worker at or above `Router:WarnAtPercent` is left
out of the plan unless no other remains, and the routed worker is listed first.

The lead also receives the paths the workers cannot edit in this job (CI files and lockfiles, according to the effective
`ProtectedFiles` policy), so it does not plan edits to them.

## Plan of the caller

A job created with `plan` (HTTP `POST /jobs` or `capataz_create_job`) never calls the lead nor reuses an earlier plan.
A subtask that names no worker gets the routed one, and the named workers join the allowed ones. The plan passes the
same `PlanValidator` as the lead's (which adds the order of subtasks that share files) and is recorded as
`plan.created` with attempt `0` and `source: "caller"`; if it is refused, or a read-only subtask would be dropped, the
job fails with the reason. A failure is not retried with a lead unless `escalateOnFailure: true`; the same applies to a
job created over MCP with `skipPlan: true`. With `skipPlan: true` and no plan, `files`, `contextFiles`, `decisions` and
`acceptance` of the request go into the single subtask.

## Questions of a worker

A running subtask of a job created over MCP may ask its caller (`POST /jobs/{id}/subtasks/{subtaskId}/question`,
through `capataz_ask_caller`). The job records `worker.question.asked`, `capataz_wait_job` returns, and the answer
(`capataz_reply_question`) goes back to the worker; `worker.question.answered` closes it, with `timedOut: true` after
`WorkerQuestions:TimeoutSeconds`, when the worker goes on with its own assumption. A job from any other channel gets
`noCaller` at once. One question per subtask waits at a time; the waiting does not count as idleness, and the subtask
limit is raised by `TimeoutSeconds`. The worker has the tool with `WorkerQuestions:InjectCapatazMcp`, on by
default ([config.md](config.md#worker-questions-workerquestions)).

## Live session for code

With `Workers:claude` `LiveSessions` and `ResumeSessions` on (the defaults), every code subtask runs in a `claude`
process that stays open, also between the rounds of a warm repair. A correction
(`capataz_steer_job`) then interrupts the current turn and goes as the next message of the same process, without a
restart; when the interrupt is not accepted within 10 s or the process dies, the worker is restarted with the
correction. The parked process is ended with the task, so its worktree can be removed.

## Guard, repair and tool environment

- When the job verification or the repair ran with the TestGuard overlay (tests restored), Capataz verifies the final
  commit again without the overlay. If the branch fails its own tests, the job ends `needs_human`. If the repair
  reverted a production change the worker had made, the job also ends `needs_human`, naming the files.
- Updated tests: when the run with restored tests fails only because those tests no longer compile against a new
  signature (compiler errors of that kind, all in restored files) and the branch's own tests pass in full, the commit is
  accepted. The job records `tests.updated` (`commit, files, warning`) and shows the warning.
- Tests that may change: `testsMayChange` of the request lists the existing test files it changes on purpose. The branch's version
  of those counts, also with an assertion removed or the file deleted; every other existing test is still restored, and a
  test that is skipped is refused in any file. Only the caller fills it, never a worker or the lead, who read the list in the prompt.
  The job records `tests.updated` with the listed files it changed and completes with that warning. When the list was
  missing, the failure names the restored files and `nextStep` (MCP) the continuation to create with them.
- Continuing work that failed: `continuesFrom` on a job that ended `failed` with `failureKind: "needs_human"` and has an
  `integrationCommit` starts from that commit. Nothing accepted that work, so the guard still compares the tests with the
  commit the failed job started from (`testBase` of the new job, carried along the thread): a test weakened there does not
  become the original. `testsMayChange` is inherited until a job of the thread completes. The diff of the new job shows only what
  it adds, but the verification and the critic look at all the work not accepted yet, even when the new job changes no file.
- `NODE_ENV` is removed from the environment of setup, verification and fix commands, so a value inherited from the
  Capataz process (such as `production`) does not skip dev dependencies or change test behaviour.

## Desktop app

`capataz-desktop.exe` (`src/Capataz.Desktop`, Windows only) is a native window around the same Web UI, plus a tray
icon and a global hotkey. It is not a second interface: the window is WebView2 showing the server's own page.

- **Server & recovery.** At start it shows a themed splash screen (no white flash) and asks `/health` (on
  `CAPATAZ_URL`, as the CLI); when nothing answers it runs `capataz.exe serve` in the background, the same logic as
  `capataz run` (`ServerBootstrap` in `src/Capataz.Client`), and waits up to 30 s. `capataz.exe` is looked up beside
  the desktop exe, or given with `--capataz <path>`. Startup errors offer action buttons (retry now, open
  `server.log`, choose `capataz.exe…`, open in browser). If the server goes offline after the UI has loaded, a native
  top banner warns and offers a button to restart the server, disappearing automatically once it is back. WebView2
  `ProcessFailed` events offer a button to recreate the control.
- **Tray.** It polls `GET /jobs?limit=50` every 3 s (served from the job summary cache). The icon renders at DPI-aware
  sizes (16/20/24/32 px) and is amber with a count badge (`1`–`9`, `9+`) when something needs you (plan ready, failed,
  partial delivery, step limit: the Web UI's "Precisa de você" inbox), blue while a job runs, green when a job finished
  since you last looked at the window, gray when idle and dull red while the server is down; the tooltip has the counts.
  Left click opens the window on the job that most needs you. The dynamic context menu lists up to 5 jobs needing
  attention (clicking opens that job), running count, "Abrir Capataz", command palette, "Nova tarefa…", "Pausar
  notificações" (1 h / until tomorrow), "Iniciar com o Windows" (`HKCU\...\Run` with `--tray`), and "Sair".
- **Notifications.** A native tray balloon (grouped when multiple arrive, listing the first items and `+N`) when a job
  finishes, fails, has its plan ready for approval or needs a human. Clicking it navigates internally without reloading
  the page, preserving Composer drafts, scroll position and open panels. Nothing already finished at startup is
  announced, cancelled and replanned jobs are not, and none is shown while the window is in front. Pausing notifications
  suppresses routine notifications, while `NeedsYou` notifications are still shown.
- **Hotkey & CLI flags.** `Ctrl+Alt+K` (global) shows the window and opens the `Ctrl+K` palette. Change it with
  `--hotkey "Ctrl+Shift+Space"` or `CAPATAZ_DESKTOP_HOTKEY`; `off` disables it. Modifiers: Ctrl, Alt, Shift, Win;
  keys: A-Z, 0-9, F1-F24, Space, Enter, Tab, Esc, Home, End, Insert, Pause. If another program holds it, a
  notification says so. Other flags: `--job <id>` (open that job), `--tray` (start hidden), `--quit` (close the running
  instance), `--new-task` (focus Composer for a new task), `--focus-needs` (open the job that most needs you), and
  `--devtools` or `CAPATAZ_DESKTOP_DEVTOOLS=1` (enable `F12` DevTools).
- **Window, theme & shortcuts.** Closing sends it to the tray; "Sair" (or `capataz-desktop --quit`) quits. One
  instance per user: a second start brings the running one to front. Window geometry (position, size, maximized state,
  zoom) is persisted in `%LOCALAPPDATA%\Capataz\desktop\window.json` and validated against connected monitors on restore.
  The form background, splash and native title bar follow the Web UI theme (presets or your own colors). Native
  shortcuts: `Ctrl+0` / `Ctrl++` / `Ctrl+-` (zoom), `F5` (reload), `Esc` or `Ctrl+W` (hide to tray), `F12` (DevTools
  when enabled). Taskbar progress reflects running/attention state, the taskbar jump list exposes new task, focus needs
  and quit, and dropping a folder on the window opens it as the project. Links to other sites open in the default
  browser. The WebView2 profile lives in `%LOCALAPPDATA%\Capataz\desktop\webview2`.
- **Not implemented.** Native Windows toast notifications with action buttons, custom frameless title bar, multi-size
  `.exe` file icon, and file-attachment drop in the Composer.

**Build and run.**

Web UI changes in `src/Capataz.Web` require `npm run build` before building or running the server and desktop app:

```
npm --prefix src/Capataz.Web run build
dotnet build src/Capataz.Desktop
dotnet publish src/Capataz.Desktop -c Release -r win-x64 -o <folder of capataz.exe>
capataz desktop
```

**Distribution.** A separate exe, not a `capataz desktop` mode inside `capataz.exe`: WebView2 and WinForms need
`net10.0-windows`, which would make the main exe Windows-only and add the Windows Desktop runtime to its 109 MiB.
The default publish is a framework-dependent single file of about 1.2 MiB (needs the .NET 10 Desktop Runtime);
`-p:SelfContained=true` gives a compressed self-contained file of about 50 MiB that needs nothing. Both need the
WebView2 Runtime, which ships with Windows 10/11 (Edge). `capataz desktop` starts the exe found beside `capataz.exe`.
The desktop exe references only `src/Capataz.Client` (no EF Core or SQLite); its logic (tray state, notification
decisions, hotkey parsing, server start, window placement, pause rules) is unit-tested there (`DesktopClientTests`).

## Layout

- `src/Capataz.Core` — domain: events and fold, workers (`IWorker`: `dsh`, `codex`, `claude`, fake), router, lead,
  jobs, budget, process runner, git worktrees, verification, queue and orchestrator, EF Core event store. No ASP.NET
  dependency.
- `src/Capataz.Server` — ASP.NET Core Minimal API, hosted services and the embedded Web UI; builds `capataz.exe`.
- `src/Capataz.Cli` — command line and interactive session.
- `src/Capataz.Client` — dependency-free client helpers shared by the CLI and the desktop app (server start, job
  polling, tray state, notifications, hotkey).
- `src/Capataz.Desktop` — `capataz-desktop.exe`: WebView2 window, tray and global hotkey (Windows).
- `src/Capataz.Web` — Web UI source (Preact + TypeScript).
- `tests/Capataz.Tests` — xUnit: fold, Codex JSONL parser (uses `%TEMP%\capataz-m0\wt-codex.jsonl` when
  present), process-tree kill, worktree manager, event store, full API flow with the fake worker.

## Race, context routing and reproduction

- **Race (`--race <2|3>`, `race` in the API, `Capataz:Race`)**: N workers of different model families (`RaceRoster.Pick`, one per family, cheapest first) solve the same request in parallel, each in its own worktree; no router, no bandit, no failover and no per-subtask repair. `RaceArbiter` verifies each branch, optionally has the diff critic review the passing ones (`Capataz:Race:UseCritic`, default `true`) and ranks them (approved review, fewer blocking/warning/note findings, fewer changed lines, lower cost). The winner is integrated and the losers' branches are deleted; with no winner the job fails with `race_no_winner` and nothing is deleted. `Capataz:Race:MaxContestants` (default 3) caps N. `--race` cannot be combined with `--plan-only`, `--plan`, `--question`, `--worker` or `--model` (exit 2). Events: `race.started`, `race.finished`. A race costs roughly 2 to 3 times a normal job.
- **Context routing (`Capataz:ContextRouting`)**: the prompt size is estimated (`PromptTokens` on `job.created`) and workers whose `MaxContextTokens` window cannot hold it are excluded (`context_too_small`); the set is never empty (if none fits, the largest window stays). Options: `Enabled` (true), `CharsPerToken` (3.5), `SafetyFactor` (1.25), `ReserveTokens` (24000), `PromptOverheadChars` (4000). Default `MaxContextTokens`: `dsh` 1,000,000, `codex` 272,000, `claude` 1,000,000 (override per worker in `Capataz:Workers:<name>`).
- **Bug-fix reproduction (`--repro` / `--no-repro`, `reproTest` in the API, `Capataz:Repro`)**: for bug-fix requests (detected by `BugFixDetector`, or forced with `--repro`) with a test command, the worker is told to write or change an automated test that fails before the fix and passes after it. After integration, `ReproChecker` applies only the test files (matched by `testFilePatterns` in `.capataz.json`, default patterns such as `**/*Tests.cs`, `**/tests/**`, `**/*.test.*`, `**/*.spec.*`, `**/test_*.py`) onto the base commit and runs the tests; the outcome is recorded in `job.repro` (`reproduced`, `compile_error`, `not_reproduced`, `no_tests`, `error`). It never fails the job: `not_reproduced`, `no_tests` and `error` hold the auto-merge (`compile_error` only with `Capataz:Repro:HoldOnCompileError`, default `false`). `Capataz:Repro:Mode` is `auto` (default) or `off`. `--repro` conflicts with `--no-repro` and `--question`.

## Race selector layers, scout, wave review and brief

- **Race selector layers**: `RaceArbiter` no longer runs the critic per candidate before ranking. Candidates that pass verification are ranked in this order: a candidate that touched tests loses; reproduction passed first (`ReproPassed`); candidates that added tests first; fewer changed lines; fewer changed files; review tier; cost; order. The reproduction check runs on each passing candidate (in sequence) when the job has `reproTest`, `Capataz:Race:ReproPerCandidate` is `true` (default) and 2 or more candidates passed. The top group tied on the first three layers, with changed lines within `Capataz:Race:TieTolerance` (default `0.2`, i.e. 20%), goes to a tie judge (`RaceTieJudge`, needs `Capataz:Race:UseCritic`): a read-only worker of a family different from every contestant sees the diffs in shuffled order, labelled A, B, C. If the judge does not decide, the first of the ranking wins. `race.finished` carries `layer` (`only`, `repro`, `tests`, `size`, `judge`) and the reason (`ranked_by_repro`, `ranked_by_tests`, `ranked_by_judge`).
- **Scout (`Capataz:Scout`, `--scout` / `--no-scout`, `scout` in the API and MCP)**: before a subtask runs, a cheap read-only worker maps the relevant files and, when possible, a repro command, and the result is added to the subtask prompt as a "Scout handoff" section. Options: `Enabled` (default `false`), `Worker` (null = the cheapest read-only worker allowed by the policy), `TimeoutSeconds` (180), `MaxHandoffChars` (4000). It is off for races and questions, never fails the subtask (a failure only records the event) and discards the handoff if the scout changed the repository. Event: `scout.finished` (worker, ok, files, cost, duration, reason); its cost enters the job total and `costByRole.scout`.
- **Wave review (`Capataz:WaveReview`)**: with `Enabled` (default `false`) and plans of at least `MinSubtasks` (default 2) subtasks, each successful subtask has its own diff (limited to its `files`) reviewed by the diff critic with a clean context (title, description and acceptance only). Blocking findings go to a `critic_feedback` repair on the subtask branch; a repair that fails leaves the subtask failed with `needs_human`. Not used in races or questions. Event: `wave.reviewed`.
- **Brief**: the plan schema has a required `decisions` array (decisions already made, passed to each subtask; plans without it still parse). The write prompt now states the closed list of files to edit (a starting point when the lead was Gemini or OpenRouter, which cannot open the repository: `filesGuessed` in the plan), the verification command, the finish criterion, the time limit and a final report of up to 5 lines. The lead prompt adds effort rules (small request, 1 subtask; medium, 2 to 3; large, up to 6; never split sequential work).
- **Overlap between folders**: `PlanValidator.Overlaps` treats a folder (path ending in `/`) as overlapping any file or folder under it, so such subtasks get a dependency.

## Worker isolation

Decision (#37, 2026-12-10): **no sandbox beyond what each CLI brings.** Workers run on your machine, as you, in a
worktree of the repository. Capataz does not put them in WSL or a container; what it does is listed below. The
"rule of two" says no agent should have all three at once: **untrusted input** (the repository, cited issues, earlier
output), **secrets** (your files, environment, logins) and **a way out** (network). Every worker reads untrusted input,
so the question is how much of the other two it has:

| Worker | Shell | Network | Secrets it can reach | Notes |
|---|---|---|---|---|
| `claude` | no (edit and read tools only, `acceptEdits`; read-only runs get read tools) | no tools for it | its own subscription login; files it can read through its read tools | API keys are removed from its environment (`ClaudeEnvironment`), so it bills the subscription |
| `codex` | inside its sandbox (`workspace-write`, or `read-only` for questions) | blocked by the sandbox | files the sandbox lets it read; its login | commands run, but writes stay in the worktree |
| `dsh` | yes (`workspace-write`, approval `never`) | not offered, but a shell can reach it | anything your user can read | the most exposed: pay-per-use and a shell |
| `copilot` | yes (each command goes through the ACP permission answer: allowed unless it names a path outside the worktree or is plainly destructive) | its web tools, after the same permission answer | anything your user can read; its GitHub login | pay-per-use and a shell, like `dsh`; read-only runs get `--deny-tool write` and edit requests are rejected |
| ACP workers (Antigravity, others) | as the agent decides | as the agent decides | as the agent decides | configure them with the narrowest permissions the agent offers |

For every worker, Capataz also does this:

| Measure | What it does | What it does not do |
|---|---|---|
| Provider keys removed | API keys of AI providers are not inherited from the server's environment, except the one each built-in worker needs and those listed in `KeepVariables` ([config.md](config.md#provider-keys-of-workers-keepvariables)) | the project's variables stay, and a shell can still read files that hold secrets |
| Checkout watch | compares the files with uncommitted changes in your checkout before and after each worker that writes, repairs included, and records `checkout.changed` ([jobs.md](jobs.md)) | it only warns: nothing is blocked or reverted, and it cannot tell who made the change |

What follows from it: do not give Capataz repositories or issues you do not trust while `dsh` (or an ACP agent with
a shell) is allowed; keep secrets out of the repository and the environment the server starts in; Capataz verifies
every change itself (build, tests, the test-tamper guard), so a worker cannot claim success it did not earn, but that
does not stop a shell from reading a file.

**`claude --bare` was evaluated and not adopted.** It would skip hooks, plugins, auto-memory and `CLAUDE.md`
discovery, but in bare mode Claude Code authenticates only with `ANTHROPIC_API_KEY` (or an `apiKeyHelper`) and never
reads the OAuth login. That would bill the API instead of the subscription, which is exactly what `ClaudeEnvironment`
prevents. `--strict-mcp-config` and `--disable-slash-commands` (with `Lead:StablePrefix`) already cut part of what bare
mode cuts.

**Amendment to #37 (2026-12-25): optional OS sandbox (`Capataz:Sandbox:Mode: os`, off by default).** It applies to the
processes of `dsh`, `copilot` and the ACP workers (Antigravity included). `claude`, `codex` and the other workers, the
`dsh` lead and `dsh` text completions (`DshLead`, `DshCompletion`), and the build and test commands run as before.

| System | What `os` does | What it does NOT do |
|---|---|---|
| Linux | runs the worker under `bwrap`: the filesystem is read-only except the worktree and `WritablePaths` (read-only runs cannot write the worktree either), `/tmp` is private, `HiddenPaths` are hidden; the worker sees only its own processes, and what it leaves running dies with it; removes secret variables; with `Network: false`, cuts the network | leaves the network open by default; anything outside `HiddenPaths` stays readable; without `bwrap` the run fails instead of running open |
| Windows | puts the process in a Job Object, which kills its whole tree; removes secret variables | **does not confine files or the network**: the worker reads and writes whatever your user can; with `Network: false` the run fails |
| Others | not supported: the run fails | |

The secret variables removed are `AWS_*`, `AZURE_*` and those that end in `_TOKEN`, `_SECRET`, `_PASSWORD`, `_API_KEY`,
`_APIKEY`, `_SECRET_KEY`, `_ACCESS_KEY`, `_PRIVATE_KEY` or `_CREDENTIALS`, except those the worker needs and the ones listed
in `Sandbox:KeepVariables`. With `Network: false` the worker reaches neither a cloud model nor a server on this machine. Copilot in the sandbox therefore does not inherit `GH_TOKEN` or
`GITHUB_TOKEN`: sign in with `copilot login` or set `COPILOT_GITHUB_TOKEN`. With the sandbox on, ACP processes are not
pooled.

## Duel mode and Bradley-Terry scores (`Capataz:Duel`)

Approved/rejected is a weak signal; a duel gives a pairwise one. With idle subscription quota (quota that would be lost at the reset: at least one window of the worker is under pace and the others are too or were not used yet, the `UnderPace` signal also used by `Admission` and `Router:PreferIdleSubscription`), a share of the plain changes runs as a 2-way race between the worker chosen for the job and an idle-quota subscription worker of another model family. Quota costs nothing in that case, so the extra run is free. It reuses the race path (`RaceRoster.Plan`, `RaceArbiter`, `RaceJudge`) unchanged.

- **Off by default.** Options: `Enabled` (`false`), `Rate` (`0.1`, share of the eligible jobs), `MinDuels` (`20`), `PriorStrength` (`4`) and `Smoothing` (`1`). With `Enabled` off nothing changes: no extra signal read, no duel, no prior.
- **Eligible jobs**: a change that would run direct (no plan) on one worker chosen by Capataz. Never a job that names workers, a model, an effort or `--force-claude`, a continuation, a plan-only job, a question or a race.
- **Result**: after the arbiter picks the winner, `duel.recorded` (winner, loser, task kind `change`, the arbiter's reason and layer) is written to the job. A duel whose other contestant never ran (`no_changes`, `not_run`) or without a winner records nothing.
- **Scores**: `BradleyTerry.Fit` fits `P(i beats j) = s_i / (s_i + s_j)` by the MM algorithm (Hunter 2004) over all recorded duels, with `Smoothing` virtual games per worker (half won) against an average worker so that scores stay finite. Scores are scaled to a geometric mean of 1; `s / (s + 1)` is the chance of beating an average worker. See them with `capataz stats --duels` or `GET /stats/duels` (global and per task kind).
- **Bandit prior**: only while `Enabled` is on, with at least `MinDuels` duels and `PriorStrength > 0`, each arm gets the scores of its worker as pseudo-counts in the bandit's `global` scope: `PriorStrength` runs, `s/(s+1)` of them successes. The narrower scopes (kind, repository and kind) inherit it as their prior, and real runs outweigh it as they accumulate. Used by `Router:Advisor` `bandit` (and recorded in the trace of the other advising modes).
