# Changelog

All notable changes to Capataz will be documented in this file.

## [Unreleased]

### Added

- Subtasks that run at the same time no longer have to share a port, a database or a cache: `environment` in `.capataz.json` gives each
  worktree its own values (`{port}`, `{id}`, `{cache}`), and `teardownCommand` cleans up what was made outside it. `exclusiveResources`
  names what cannot be copied: only one subtask uses it at a time, over every job, and a worker that falls gives it back. With
  `Capataz:Swarm:OutOfScope` `replan`, a subtask that changes files it had not declared makes the ones that need them wait for it.
- Privacy level per repository: any provider, only those that do not train on your content, a list of your own, or only models on
  this machine (`Capataz:Privacy`, and `privacy` in `.capataz.json`). It holds for every call, failover and repair included; with
  no provider allowed the job stops and says why (`failureKind: "privacy"`). The policy of each provider is recorded with its source and
  date, and an unknown one is not allowed in the restricted levels. The job shows who received its content (`sentTo`, event `data.sent`).
- Versions of a conversation: redoing an answer or editing a question, also the first one, makes another version of that request,
  and the arrows above it switch between them; the next message goes on from the version on the screen. "Branch from here"
  continues from any earlier message. Nothing is deleted, and branching does not undo changes made to files. New optional
  field `versionOf` in `POST /jobs`.
- The filter of the session list also searches the text of the answers and opens the conversation at the one found
  (`GET /jobs/search`).
- Remote sessions: an answer being written shows from its first word on another device and after a reconnection; a message whose
  answer was lost on the way is asked for again without creating a second job (`idempotencyKey` now works for any channel of
  `POST /jobs`); the page replaces a connection that died without an error, follows a job resumed elsewhere and says when it
  has no connection. Two devices resuming or merging the same job at once no longer end in an error or a double record. What was
  tried, before and after, is in `docs/remote-sessions.md`.
- A worker that takes over a subtask gets a record of the attempts before it: why they stopped, the commit, the last result of
  each command they ran and their last message. A correction sent to a running worker now also reaches the ones that take
  the subtask over and its repair; before, it was lost when the worker changed.
- Remote access: one token per device, with an expiry (`capataz remote add <name> --days 30`); `capataz remote list` and
  `remote revoke <id>` show and end tokens and browser sessions. The Web UI lists and revokes them too, and shows the record
  of sensitive actions (Settings > Advanced > Integrations). Each browser now has a session of its own instead of the token.
- Sessions of the same project see each other: the lead, the workers, questions and chat get a short list of the jobs changing
  the same repository and of the ones that finished recently (`Capataz:Sessions`, on by default). It comes from the job events and
  calls no model. New job event `sessions.injected`.
- Agent visualizer: the conversation draws who is working on a request (a graph when it fits, a plumb line when it does
  not), with the explorers that read the repository before the plan, and the Team tab shows the same agents in an orbit
  that can be enlarged over the conversation. New job event `scout.started`.
- Providers page: each provider links to the page that creates its API key or installs it; the key can be pasted on the
  screen (saved in the user's environment variable, then the server restarts), and OpenRouter (and OpenCode) connect in
  one click through OpenRouter's OAuth. New endpoints `POST /config/keys/{provider}` and `/config/openrouter/connect`.
- Groq and Cerebras (the `OpenAiCompatible` presets) are listed on the Providers page, with a link to create the key and
  the key field.
- Team page: two new rows, Route (`Router.Providers`) and Titles and memory (`Memory.Providers`), where Groq, Cerebras
  and the other `OpenAiCompatible` entries can be chosen once connected.
- Checkout watch: when files of your checkout change while a worker runs, the job records `checkout.changed` and the Web
  UI and the CLI warn you. Nothing is reverted and the job does not fail.
- Expired Claude login: the quota panel says so and offers the command to log in again (`loginRequired` in
  `/claude/usage`, `loginCommand` in `/usage`).
- Spend by outcome: statistics say how much went to jobs that were used, answered, discarded, failed or are still
  pending (`byOutcome` in `/stats`, also in `capataz stats` and the Statistics screen).
- Passive mode in the Claude Code plugin (0.2.0): when a session's Claude spend or quota runs high, it suggests
  delegating to a worker with headroom. It is on by default; `/capataz:passive off` turns it off.

- Remote mode: limit of changes and of wrong tokens per minute (`429` with `Retry-After`), event streams closed when the
  token is rotated, and a record of sensitive actions in `<data>/audit.jsonl`, printed by `capataz remote log`.
- Plans: two subtasks that write the same migrations or generated folder, or a package manifest and its lockfile, run one
  after the other even when the lead did not say so.

- Statistics: how many changes came right the first time, how many needed help, repairs per job and median time, compared
  between the jobs reviewed as correct and as wrong (`delivery` in `/stats`, also in `capataz stats`). What each number
  means is in `docs/metrics.md`.
- Chained jobs: a job can wait for others to be completed, verified or merged and then start by itself, from their result or
  from the current branch (`waitFor` and `waitUntil` in `POST /jobs` and in `capataz_create_job`, `capataz run --after`). It
  does not start if one of them fails. `POST /jobs/{id}/release`, `capataz release` and a button in the Web UI start it
  without waiting. New job event `job.ready`.
- Pause a project, with a reason and an optional date to go on: its new jobs wait, its automatic tasks call no model, and the
  running ones finish or are paused with it. Taken back, the queue leaves in order, one job at a time. In the Web UI, in
  `capataz workspaces pause|resume`, in `POST /workspaces/{id}/pause|resume` and in two new MCP tools.
- `GET /stats/free-calls` says what the free calls were made for: `role` in each task and the total in `byRole` (`plan`, `worker`,
  `repair`, `review`). Before, everything outside a subtask looked like the lead, the review included.

### Changed

- At the free-call cap of a job, or on a 429, the work goes to the next free model, then to another free worker with what was
  already done, and the job pauses only when none is left, saying when the first one is back. Before, the first refusal paused
  it. It never goes to a paid model for that reason, the plan included.
- The free-call cap of a job counts per quota day (00:00 Los Angeles for Gemini, 00:00 UTC for the others) instead of for the
  whole life of the job. Resuming on the same day still gives no calls back.
- Without quota left on its main model, the free Gemini lead asks the next full Gemini model before the reserve lead, and
  the light one too when the reserve is OpenRouter with free models only.
- A free Gemini model that is down no longer closes the whole provider for hours when the other models are out of daily quota.
- `meta/muse-ember-1.1:free` left the default lists: OpenRouter no longer offers it for free.
- Plans on free models wait less: a slow OpenRouter model gets a second free one beside it after 45 seconds and the first
  complete answer is used, and one explorer that ended is enough to shorten the wait for the others.
- Swarm: subtasks planned for a free worker are shared between the free workers of the job, by quota, instead of all
  running on the one the lead named.
- **Behavior change:** agent processes no longer inherit the API keys of AI providers from the server's environment.
  A `Command` or ACP worker that relied on an inherited key must now list it in `KeepVariables` (configuration file only,
  see "Provider keys of workers" in `docs/config.md`). The project's own variables are still inherited.

### Fixed

- A 429 of OpenRouter under the free-call cap is recorded as such: the model, or the account on a daily limit, is left out until it
  is back. Before, it counted as an ordinary call.
- The free balance of a worker considers every free model it may use, and covers `free-http`. Before, `opencode` was judged by the
  first model of its list only.
- An answer redone in a chat with Claude no longer reads the answer it replaces: the process kept between two messages answers
  both in the same session, which was resumed as if it stopped at the earlier message.
- A request for an action outside the repository (such as calls to a service) no longer ends with a useless file made only to have
  a change: the worker says `STATUS: done_outside`, and the job ends without a commit, with its report as the answer and not
  verified (`doneOutside`).
- The diff critic no longer picks a CLI whose executable is missing, and a job without a review says why each provider gave none.
- A job whose worker said why no file needed changing is no longer shown as stopped at the step limit in the Web UI and the desktop.
- Parallel subtasks on free models no longer pile up on one model or go over the limit per minute: OpenCode runs spread
  over `OpenCode.Models`, their requests to OpenRouter are counted and wait for a slot, and Gemini is limited per model
  instead of over all of them. See "Free-tier routing" in `docs/config.md`.
- `capataz update --wait` (and `--rollback --wait`) right after another update no longer takes the end of the earlier one for
  its own and returns before anything was installed.
- The cost of a Claude run that resumes a session no longer counts again what the session had already cost (while the
  server has not been restarted since).

## [0.1.0-beta.4] - 2026-12-21

### Added

- Windows installer `capataz-<version>-win-x64-setup.exe` (Inno Setup, `scripts/Capataz.iss`), built by `Pack-Capataz.ps1`, attached to each release and listed in `SHA256SUMS`.
- Release workflow prepared to sign `capataz.exe`, `capataz-desktop.exe` and the setup.exe with SignPath (only when the SignPath variables are set), and to generate the winget manifest `DaviLuisSantos.Capataz`, submitted only for final versions. See `docs/code-signing.md` and `docs/privacy.md`.
- `Pack-Capataz.ps1 -Stage All|Publish|Setup|Package` and `scripts/New-WingetManifest.ps1`.
- Portuguese and English in the Web UI, the CLI and the desktop app (`--lang`, `CAPATAZ_LANG` or the system language).
- New icon, a foreman in a wide-brimmed hat. In the app it follows the theme, or stays in the brand colours.
- Presentation page at https://capataz.daviluis.dev/, in Portuguese and English.
- The setup.exe shows a privacy notice and supports silent removal (`QuietUninstallString`, keeps the data).
- End-to-end install and update test (`scripts/Test-InstallUpdate.ps1`) in the release workflow: installs an older setup.exe, updates through the same call as the "Update" button, reinstalls on top and uninstalls keeping the data. A failure stops the release. It also runs on demand (`workflow_dispatch`).
- `CAPATAZ_RELEASE_FEED` points the update check and download to another release feed (used by the test).

### Changed

- `capataz mcp`: the job tools answer with a summary and the next step instead of the whole state (`full: true` brings it back), warn when a result was not verified, and refuse unknown or mistyped arguments. The server now sends usage instructions, describes every parameter and marks read-only and destructive tools.
- `capataz_create_job` requires `question`, returns the existing job when a request is repeated (`duplicate: true`), and its jobs are left out of the `Router:PlanTrialRate` draw.
- A request with `question: false` that the router took for a question now gets the plan a cheap worker needs, as any routed change.
- Executables and installers identify the publisher as `Davi Luis` and the product as `Capataz`.
- The default update channel follows the installed version: `beta` for a pre-release, `stable` for a final one. A configured `Update:Channel` is kept.
- The diff critic reviews a large diff in up to 8 parts instead of cutting it, and names the files that did not fit.
- The lead's plan covers every occurrence, null values, security and tests.
- The setup.exe is the main way to install on Windows (README and site); `install.ps1` stays as an alternative.

### Fixed

- The answer to a question cites the files in the repository, not in the temporary worktree it was answered from.
- `capataz doctor` shows the real state of `Gemini:FreeTierOnly`; it always said off.
- A plan whose subtasks hold placeholder text ("invalid", "TODO") is rejected and asked again, instead of running and committing "capataz: invalid".

## [0.1.0-beta.3] - 2026-12-18

### Fixed

- `install.sh` finds the releases again: the GitHub API returns the JSON on one line.
- `install.ps1` finds the releases on Windows PowerShell 5.1.
- Linux: `capataz update` run inside a clone of Capataz updates the installed package instead of refusing.
- `capataz update --wait` no longer waits 10 minutes when the update is cancelled right away.


## [0.1.0-beta.2] - 2026-12-18

### Added

- One-line install: `install.ps1` (Windows: `PATH`, Start menu shortcut, "Installed apps" entry) and `install.sh` (Linux), attached to each release with `SHA256SUMS` and `release.json`.
- `capataz update` rewritten in C#: release channels (`Update:Channel`, `stable` or `beta`), `--version`, `--check`, `--rollback`, `--status`, SHA-256 check of the package, previous version kept in `previous\`.
- Database backup before pending migrations (the 3 newest are kept), restored by `capataz update --rollback`.
- `capataz uninstall [--keep-data] [--yes]`.
- New-version notice in `capataz status`, the Web UI and the desktop app (`Update:Check`, `GET /admin/update/available`).

### Changed

- `Update-Capataz.ps1 -FromRelease` now calls `capataz.exe update --wait`.

## [0.1.0-beta.1] - Public Beta

Initial public beta release of Capataz, a local orchestrator for coding agents.

### Added

- **Orchestration & Routing**:
  - Autonomous request router deciding between direct answers, single-worker execution (`--skip-plan`), or lead-planned subtask graphs.
  - Lead planning support (Claude CLI, DeepSeek via `dsh`, and configurable providers).
  - Isolated git worktree and branch per subtask (`capataz/job-{id}/{subtask}`), merged into an integration branch (`capataz/job-{id}/integration`).
  - Optional multi-worker race mode (`--race 2|3`), context-window routing (`Capataz:ContextRouting`), bug reproduction verification (`--repro`), and optional diff reviewer.
- **Workers & Providers**:
  - Support for DeepSeek (`dsh`), Codex CLI, Claude CLI, Gemini, OpenRouter / OpenCode, Antigravity, and `AcpWorker`, with automatic provider detection and worker failover.
- **Verification & Repair**:
  - Backend-managed build and test verification in a separate clean worktree with timeouts (workers only edit).
  - Two-tier automatic repair (cheaper worker first, then Claude escalation) with `needs_human` fallback preserving branches on exhaustion.
- **Interfaces & Platform**:
  - HTTP API, SSE event stream, and append-only SQLite event log with job resume support (`POST /jobs/{id}/resume`).
  - CLI (`capataz`), Web UI (session grid, inbox, statistics), and Windows desktop app (`capataz-desktop.exe`).
  - Budget tracking and monthly/call limits, telemetry/statistics (`capataz stats`), MCP server, webhooks, per-project auto-merge, and self-updater (`capataz update`).
  - Pre-built self-contained x64 packages for Windows (`win-x64.zip`) and Linux (`linux-x64.tar.gz`).
