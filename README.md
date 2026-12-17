# Capataz

Capataz is a local orchestrator for coding agents. You write a request in plain language; a router decides whether
it only reads the repository or changes it, which worker runs it and whether it needs a plan. Workers (DeepSeek
`dsh`, Codex, Claude) work in isolated git worktrees, the backend verifies changes by running the tests in a
**separate clean worktree**, and the result (an answer, or an integration branch and its diff) is returned through an
HTTP API, a CLI and a Web UI.

The worker only edits. The backend runs the tests, with a timeout, so a worker stuck in its own test
loop cannot hang the task.

Plan, status and backlog (in Portuguese): [`docs/PLANO.md`](docs/PLANO.md).

## Install (beta)

Packages are on the [releases page](https://github.com/DaviLuisSantos/capataz/releases), for x64 only. They need no
.NET installed, only git and one provider (below). While the repository is private, downloading them needs a GitHub login.

| Platform | Package | What it has |
|---|---|---|
| Windows | `capataz-<version>-win-x64.zip` | CLI, server and Web UI (`capataz.exe`), desktop app (`capataz-desktop.exe`), updater |
| Linux | `capataz-<version>-linux-x64.tar.gz` | CLI, server and Web UI (`capataz`), `install.sh`. No desktop app |

**Windows.** Extract the zip into `%LOCALAPPDATA%\Programs\Capataz`, then in that folder:

```powershell
.\capataz.exe doctor
.\capataz.exe serve
```

**Linux.** Extract the package into a folder of its own and run the installer in it. It copies the files to
`~/.local/opt/capataz` and links `~/.local/bin/capataz` (`sh install.sh --help` lists the options):

```sh
mkdir capataz-pkg && tar -xzf capataz-*-linux-x64.tar.gz -C capataz-pkg
sh capataz-pkg/install.sh
capataz doctor
capataz serve
```

Then open `http://127.0.0.1:5317`.

**One provider is required** to plan and change code: the `claude` or the `codex` CLI on `PATH` and logged in, or an API
key in `GEMINI_API_KEY` or `OPENROUTER_API_KEY`. Ollama alone is not enough, since it cannot be the lead. Capataz picks
the one this machine has (see [docs/config.md](docs/config.md)); with none, the server still starts, and `capataz doctor`
and the startup log say what to install.

**Update.** `capataz update` downloads the newest release, pre-releases included, replaces the files and restarts the
server. By hand it is `Update-Capataz.ps1 -FromRelease` on Windows and `install.sh`, in the installed folder, on Linux.

## Run from source

Requirements: .NET 10 SDK, git, and on `PATH` the CLIs you use: `dsh` (with its API key), `codex` and `claude`
(logged in).

```powershell
dotnet test
dotnet run --project src/Capataz.Server -c Release -- serve
```

`dotnet test` runs the fast tests (about a minute). End-to-end variations are marked `[Trait("Category", "Slow")]` and stay out of
it; the release runs everything with `dotnet test tests/Capataz.Tests -p:AllTests=true`. An explicit `--filter` includes the slow ones it matches.

The server project is the same binary as the CLI, so running it from source needs the `serve` argument: without
arguments in a terminal it opens the interactive CLI session instead (see "Conversation UI" below).

The server listens on `http://127.0.0.1:5317` only (loopback, whatever `--urls` says), unless remote mode is on
(see "Remote access" below).
Settings (`appsettings.json`, environment `Capataz__X`, or `--Capataz:X=...`):

| Setting | Default | Meaning |
|---|---|---|
| `Capataz:Port` | `5317` | Loopback port |
| `Capataz:Remote:Listen` | off | Extra address for other machines, e.g. `0.0.0.0:5317`, `[::]:5317` or the address of one interface; requests not from loopback then need the access token (see "Remote access") |
| `Capataz:MaxConcurrency` | `6` | Tasks running at once; with `AutoConcurrency` on, this is the ceiling of a limit that follows the free RAM (a DSH worker uses ~1.3 GB, a Codex run ~1 GB) |
| `Capataz:MaxConcurrentVerifications` | `3` | Build/test verifications at once across tasks, repairs and integration (`0` = no limit); waiting for a slot does not count against the timeout |
| `Capataz:AutoConcurrency` | `true` | Limit `MaxConcurrency` to `(free RAM - ConcurrencyReserveMb) / ConcurrencyPerWorkerMb` (minimum 1), recalculated every `ConcurrencyRecheckSeconds` with the RAM of the active workers counted as available; lowering the limit does not interrupt running tasks, it only makes new ones wait |
| `Capataz:ConcurrencyRecheckSeconds` | `30` | Seconds between recalculations of the auto limit (`0` = only at startup) |
| `Capataz:ConcurrencyReserveMb` | `2048` | RAM kept free for the system by the auto limit |
| `Capataz:ConcurrencyPerWorkerMb` | `1536` | RAM assumed per concurrent worker by the auto limit |
| `Capataz:DataDirectory` | `%LOCALAPPDATA%\Capataz` / `~/.local/share/capataz` | Database, logs, worktrees |
| `Capataz:CodexExecutable` | `codex` | Resolved through `PATH`/`PATHEXT` (`codex.cmd` on Windows) |
| `Capataz:EnableFakeWorker` | `false` | Registers the in-process `fake` worker |
| `Capataz:ReuseQuestionWorktree` | `true` | Questions reuse one worktree per repository (see "Question mode") |
| `Capataz:ContextMaxChars` | `60000` | Size limit of the earlier conversation sent with a continuation (see "Conversation context") |
| `Capataz:DirectAnswer` | `true` | Answer questions in the repository folder when the worker allows it (see "Direct answer") |
| `Capataz:Workers` | built-in | Worker catalog (see "Workers") |
| `Capataz:TestGuard` | `true` | Protects verification from tampered tests: existing tests a worker modified or deleted are restored from the base commit before the build/tests run, and added `skip`s or removed asserts are flagged (`tests.guarded` event) |
| `Capataz:ProtectedFiles:Ci` | `true` | A diff that changes CI configuration (`.github/workflows/**`, `.gitlab-ci.yml`, `.gitlab-ci/**`, `azure-pipelines*.yml`, `.circleci/**`, `Jenkinsfile`) is flagged like a tampered test (`ci-changed` in `tests.guarded`; the subtask fails, the integration or repair attempt goes to repair, a race contestant is out with status `tampered`), unless the request mentions CI, workflows or pipelines |
| `Capataz:ProtectedFiles:Lockfiles` | `true` | Same for a lockfile (`package-lock.json`, `pnpm-lock.yaml`, `yarn.lock`, `packages.lock.json`, `poetry.lock`, `Cargo.lock`, `go.sum`) changed when no manifest of its ecosystem (`package.json`, `*.csproj`/`Directory.Packages.props`, `pyproject.toml`, `Cargo.toml`, `go.mod`...) changed in the same diff (`lockfile-orphan`). Lockfiles written by the lockfile sync are never flagged |
| `Capataz:ValidateCommands` | `true` | Before the lead runs, checks that the first program of the job's test and build commands can be found (on `PATH`/`PATHEXT` or in the repository root; shell builtins, variables and paths are not judged). If not, the job fails at once with failure kind `test_command_not_found`. Nothing is executed |
| `Capataz:VerifyEachWave` | `false` | After each wave of the plan (subtasks at the same dependency depth) that has `verifyAlone: false` subtasks, merges their branches on the base in a throwaway worktree and runs the build command (the test command without one) once; the next wave waits for it. A failure stops the job with failure kind `wave_verify_failed`; a merge conflict skips the check (the integration resolves it). The last wave is left to the integration. Event: `wave.verified`. Not used in races or questions |
| `Capataz:InterruptGraceSeconds` | `5` | On cancel or timeout a process is interrupted (Ctrl+C / SIGINT) and given this long to exit by itself before its tree is killed (`0` = kill at once) |
| `Capataz:CircuitBreaker:QuotaExhaustedMaxSeconds` | `18000` | Upper bound of the circuit opening after a quota exhaustion (the cooldown is the reset time the provider reported, never longer than this) |
| `Capataz:CircuitBreaker:QuotaKnownResetMaxSeconds` | `691200` (8 days) | Upper bound of the circuit opening when the reset time is explicit (`resetsAt`, `retryAfter`, "Resets in 114h59m"); `QuotaExhaustedMaxSeconds` applies only when the reset is unknown |
| `Capataz:Budget:SubscriptionWindowThreshold` | `0.95` | Fraction of a subscription window (5 h / weekly) above which the budget guard stops routing to that worker |
| `Capataz:Budget:QuotaWeights` | `off` | `fitted`: a Claude run in flight holds the share of the 5 h and 7 d windows its tokens are expected to use (see "Quota weights by token kind"); the budget guard and the router's paced quota count it |
| `Capataz:Budget:QuotaWeightsMinSamples` | `20` | Usable samples (Claude calls with a quota delta and no concurrent call) below which the token weights are not fitted |
| `Capataz:Golden:AlertDropPoints` | `10` | Approval drop, in percentage points against the previous run, from which `capataz golden report` warns and exits 1 |

Data directory layout: `capataz.db` (event log), `logs/{taskId}.jsonl` (raw worker stdout),
`logs/{taskId}.stderr.log`, `worktrees/{taskId}` and `verify/{taskId}` (both removed when the task ends), and
`qworktrees/{hash}` (the shared question worktree of each repository, kept between runs).

### Requests from other sites

A page open in your browser can send requests to the local server, so every request other than GET, HEAD and OPTIONS is
checked for its origin, on loopback too, and answered `403` when it comes from another site:

- with `Sec-Fetch-Site`, only `same-origin` and `none` pass;
- without it, an `Origin` must have the same host and port as `Host` (`null` is refused);
- with neither header (CLI, MCP, scripts, `curl`) the request passes.

A reverse proxy in front of Capataz must therefore keep the original `Host`.

### Remote access

Off by default. To send tasks from another machine, set `Capataz:Remote:Listen` (for example in
`<data>/config.json`: `{"Capataz": {"Remote": {"Listen": "100.64.0.5:5317"}}}`) and restart the server. It keeps
listening on loopback and also listens on that address (`0.0.0.0:<Port>` or `[::]:<Port>` replaces the loopback
binding, which it covers).

- **Token.** Every request that does not come from loopback must carry the access token, a random 32-byte value
  (base64url) created on first use in `<data>/remote-token` (mode `0600` on Linux/macOS; on Windows the data
  directory is in the user profile). Without it, or with a wrong one, the answer is `401`. Loopback requests need no
  token. On the server machine, `capataz remote token` prints it and `capataz remote token --rotate` replaces it;
  the running server picks up the new token at once and the old one stops working.
- **CLI and MCP.** On the other machine set `CAPATAZ_URL=http://<server>:5317` and `CAPATAZ_TOKEN=<token>`; both are
  sent with every request (`Authorization: Bearer <token>`), including `capataz mcp`. Any other client does the same.
- **Web UI.** Open `http://<server>:5317/?token=<token>` once: the server answers with a cookie (`HttpOnly`,
  `SameSite=Strict`, 30 days, `Secure` over HTTPS) and redirects to the same address without the token. Live
  updates (SSE) use the cookie too. Rotating the token logs the browser out.
- **Paths.** `repoPath` and every other path are paths of the server machine; nothing is synced between machines.
  Picking a folder in the Web UI (`/ui/folders`, `/ui/pick-folder`, `/ui/repositories`) stays local-only.
- **DNS rebinding.** A loopback connection addressed to a name other than `localhost`/`127.0.0.1`/`[::1]` is still
  answered `421` unless it carries the token (as a local reverse proxy would); with remote mode off, everything that
  is not loopback is answered `421`.

Prefer a private network or a tunnel to exposing plain HTTP: Tailscale or WireGuard (listen on the tunnel address,
e.g. `100.x.y.z:5317`), or SSH port forwarding, which needs no remote mode at all since the request arrives on
loopback (`ssh -L 5317:127.0.0.1:5317 server`, then `CAPATAZ_URL=http://127.0.0.1:5317` with no token). The token
travels in clear over HTTP. There is no TLS code of its own: for HTTPS, add an endpoint with your certificate through
Kestrel's standard configuration (here the plain endpoint stays on loopback, and `Remote:Listen` set to it only turns
remote mode on; keep the certificate password in the environment, `Kestrel__Endpoints__Https__Certificate__Password`):

```json
{
  "Kestrel": {
    "Endpoints": {
      "Https": {
        "Url": "https://0.0.0.0:5318",
        "Certificate": { "Path": "C:/certs/capataz.pfx" }
      }
    }
  },
  "Capataz": { "Remote": { "Listen": "127.0.0.1:5317" } }
}
```

Any endpoint configured this way gets the same rules: requests from other machines need the token, and remote mode
must be on (`Remote:Listen` set) for them to be accepted.

## API

Errors use `application/problem+json` (ProblemDetails; validation errors under `errors`).

| Method | Path | Result |
|---|---|---|
| `POST` | `/tasks` | `202` + derived state. Body: `{ repoPath, prompt, worker, testCommand, timeoutSeconds?, baseRef? }` |
| `GET` | `/tasks/{id}` | Derived state |
| `GET` | `/tasks/{id}/events` | Server-Sent Events (see below) |
| `GET` | `/tasks/{id}/diff` | `text/x-diff` from the base commit to the task commit; `409` if nothing was committed |
| `POST` | `/tasks/{id}/cancel` | `202` (running: process tree killed), `200` (was queued), `409` (already finished) |

`repoPath` must be an absolute path inside a git work tree (it is normalised to the top level).
`baseRef` defaults to `HEAD`. `timeoutSeconds` (1–86400) applies to the worker and, separately,
to the test command; when omitted it is `Capataz:SubtaskTimeoutSeconds` (brought into that range).
`worker` is `dsh`, `codex` or `claude` (or `fake` when enabled).

```powershell
$body = @{ repoPath = "C:\src\myrepo"; prompt = "Make the tests pass"; worker = "codex";
           testCommand = "dotnet test"; timeoutSeconds = 900 } | ConvertTo-Json
$task = Invoke-RestMethod -Method Post http://127.0.0.1:5317/tasks -ContentType application/json -Body $body
curl.exe -N "http://127.0.0.1:5317/tasks/$($task.id)/events"
```

### Server-Sent Events

The stream replays the durable events after `Last-Event-ID` (header, or `?lastEventId=`), then follows
live and closes after the terminal event. Durable events carry `id: <seq>`; worker and test output is
streamed as non-durable `worker.output` / `verify.output` events **without** an id, so a reconnect
resumes from the last durable event. A `: keep-alive` comment is sent every 15 s.

For DSH runs, each tool call is also streamed as a transient `worker.activity` event (never stored), with `data`
`{ step, tool, target, scope, description }` (unknown values are `null`), for example
`{"step":12,"tool":"read","target":"scripts/status.ts","scope":null,"description":null}`.

Every worker (Claude, Codex, Antigravity, DSH, ACP, Gemini, OpenCode), the repairs, the lead and the direct answer also emit a
transient `tool.call` event on the job stream, one per change of state of a call (it starts as `running`, then ends `ok`, `error` or
`unknown`). Its `data` is the whole call, not a delta: `{ id, seq, taskId, subtaskId?, source, worker?, kind, tool, target?, scope?,
description?, state, at, endedAt?, durationMs?, exitCode?, error? }` (camelCase, nulls omitted). `kind` is `read`, `search`, `edit`,
`command`, `web` or `other`; `source` is `worker`, `repair`, `lead` or `answer`. A reader keeps the record of highest `seq` per `id`.
`target` and `error` are one line, and tokens such as `Bearer ...`, `sk-...`, `ghp_...` and `key=value` pairs for key, token,
password and secret are masked (common formats only, not every secret). The CLI ignores the event.

**Activity file.** The same records are appended to `logs/<jobId>.activity.jsonl`, one file per job (the id of a repair task is not
durable, so a file per task would lose the repairs). It is what `GET /jobs/{id}/activity` reads and what the Web UI timeline loads for a
finished job; the raw `logs/<taskId>.jsonl` stays as the source of the Console tab. Failing to write it never stops a worker.

```
id: 8
event: task.completed
data: {"taskId":"…","seq":8,"type":"task.completed","occurredAt":"…","payload":{"approved":true}}

event: worker.output
data: {"taskId":"…","type":"worker.output","occurredAt":"…","data":{"stream":"stdout","line":"{…codex JSONL…}"}}
```

## Event model

The SQLite table `events` (`id, taskId, seq, type, occurredAt, payload`) is the single source of truth.
It is append-only: EF refuses modified/deleted rows and database triggers abort any `UPDATE` or `DELETE`.
A task's state is always computed by folding its events (`TaskProjection.Fold`).

| Event | Payload |
|---|---|
| `task.created` | `repoPath, prompt, worker, testCommand, timeoutSeconds, baseRef, baseCommit, model, effort` |
| `worktree.created` | `path, branch` (`capataz/{taskId}`), `baseCommit` |
| `worker.started` | `worker` |
| `worker.finished` | `exitCode, tokens, durationMs, timedOut, cancelled, finalMessage`; `quota` for a Claude run (see below) |
| `changes.committed` | `commit, files` (`git add -A` + commit in the task worktree) |
| `verify.started` | `command, commit` |
| `verify.finished` | `passed, exitCode, timedOut, durationMs, outputTail` (last 40 lines) |
| `task.completed` | `approved` (tests passed or not), `verified`, `noChanges` (see "No file changed"), `partial` (see "Partial delivery") |
| `task.failed` | `reason` (timeout, no changes and no answer, `interrupted`, unexpected error) |
| `task.cancelled` | `reason` |

Derived status: `queued → running → verifying →` one of `approved` ("verified and approved"),
`rejected` (tests failed), `failed`, `cancelled`.

Lifecycle: create branch `capataz/{id}` + worktree at the base commit → run the worker → commit
everything → if nothing changed, finish as described in "No file changed" → otherwise create a clean detached worktree at the commit, run the
test command there with a timeout, remove it → remove the task worktree (the branch is kept) →
terminal event. On timeout or cancel the whole process tree is killed; a job's subtask cancelled by request also loses
its branch (it holds no finished work), so a cancelled job leaves no worktree and no `capataz/*` branch of an unfinished
subtask (branches of subtasks that already succeeded stay for `resume`; a standalone task keeps its branch). Tasks are queued in memory;
on startup a task created through `/tasks` that is still `queued` is enqueued again from the event log, so it
survives the restart. A task that was already running (or verifying), and any unfinished subtask of a job,
becomes `task.failed` with reason `interrupted`.

## M2a: jobs (lead + subtasks)

A **job** is a request in plain language. A *lead* (the `claude` CLI, planning only, never editing) turns it
into a plan of **subtasks**; each subtask then runs as an ordinary task (worker edits in its own worktree,
Capataz verifies) on the same queue, so `MaxConcurrency` still bounds the whole server. Workers: `dsh`
(DeepSeek, priced per token), `codex` and `claude`. `/tasks` works exactly as in M1.

1. `plan.requested` / `plan.created`: the lead gets up to **two attempts**; the second one receives the error
   of the first (unreadable answer or validation errors). Two failures give `plan.rejected` + `job.failed`.
   When an attempt runs out of turns (`Lead:MaxTurns`), Capataz writes `plan.replan` and asks once more (once per job,
   adding an attempt when it was the last one, on the escalation model) to answer from what it already read, without
   exploring. A request identical to an earlier one (same normalized prompt, repository, base commit, plan schema, allowed workers
   and lead model) reuses that job's plan instead of calling the lead: `plan.created` then has `reusedFrom` (the job
   id) and no lead attempts, so the stats count no lead call. A plan whose job failed is not reused.
   The validator checks ids, dependencies, cycles and allowed workers, and **adds a dependency** between two
   subtasks that declare the same file (reported in `addedDependencies`). `plan.created` has `firstSubtaskMs`: the time
   from the start of the accepted lead attempt until its first subtask could start.
   With `Lead:StreamPlan` (off by default), the Claude lead streams its structured output (`--include-partial-messages`)
   and Capataz reads the plan while it is written: a **root** subtask (no `dependsOn`, valid on its own, sharing no file
   with an earlier subtask) starts as soon as its JSON object closes (`plan.early_dispatched`), provided the plan
   already said `atomic: false` and a second subtask has begun. When the final plan arrives, an early subtask it has
   unchanged and still a root keeps running (`plan.created` lists it in `earlySubtasks`); one it changed, dropped or made
   wait, or every early one when the attempt gives no valid plan, is cancelled and its branch deleted
   (`plan.early_discarded` with `changed`, `vanished`, `not_root`, `whole_job` or `plan_invalid`). Questions and
   `planOnly` jobs never start early. The trade-off: a discarded subtask's worker time is spent for nothing, so it pays off
   when leads rarely revise subtasks they already wrote.
2. `planOnly: true` stops there (`job.completed` with `planOnly`, job status `planned`).
3. Otherwise every subtask whose dependencies succeeded starts. Its branch is
   `capataz/job-{last 8 hex of the job id}/{subtaskId}` and, before the worker runs, the branches of all its
   direct and transitive dependencies are merged into its worktree (a conflict fails the subtask).
4. `buildCommand` (optional) is the verification of each subtask; without it a subtask is approved without
   verification (`task.completed` has `verified: false`). `testCommand` is optional; when given it is run
   against the integrated result (see below). Without it the job skips the final verification and repair and
   ends `completed` with `unverified: true` ("concluído sem verificação" in the Web UI).
5. A failed subtask marks its transitive dependents `subtask.skipped` ("dependency X failed"), lets the
   running ones finish and ends the job with `job.failed` ("subtask X failed: ...; completed: [...]").
   Nothing is merged into your branch: results stay in the `capataz/job-*` branches.

| Method | Path | Result |
|---|---|---|
| `POST` | `/jobs` | `202` + job state. Body: `{ repoPath, prompt, testCommand, buildCommand?, allowedWorkers?, baseRef?, planOnly?, question?, skipPlan?, model?, effort? }` (see "Router"). Omitted choices are made by the router; a planned job gets `["dsh","codex"]` unless `allowedWorkers` says otherwise; **list them from cheapest to most expensive**, the lead prefers the first |
| `GET` | `/jobs/{id}` | State, folded from the events (404 if unknown) |
| `GET` | `/jobs/{id}/events` | SSE of the whole job: its own events plus every subtask's task events and live worker output |
| `GET` | `/jobs/{id}/activity` | The tool calls of the job: `{ truncated, approximate, lastSeq, items: ToolCall[] }`, in order of start, the 1,000 most recent at most (`truncated`). Read from the job's activity file; `approximate: true` when rebuilt from the raw logs of a job that predates it (no durations). `404` unknown job |
| `POST` | `/jobs/{id}/cancel` | `202` cancelling, `200` cancelled before start, `409` already finished, `404` unknown |
| `POST` | `/jobs/{id}/subtasks/{sid}/steer` | Body `{ text }`: corrects the running worker without cancelling the job (`/corrigir`). `202 { subtaskId, taskId, method }`, `409` subtask not running, `404` unknown job or subtask. `POST /jobs/{id}/steer` targets the running subtask scheduled last |

**Correcting a running worker (`/corrigir`).** Codex through the app-server gets `turn/interrupt` and then a new
`turn/start` with the correction on the same thread (`method: "turn_interrupt"`); an ACP worker gets `session/cancel`
and a new `session/prompt` in the same session (`"session_cancel"`); any other worker is stopped and runs the same
subtask again in the same worktree, keeping what it already changed, with the original prompt plus a
"Correction from the user:" section (`"restart"`). Each correction writes `subtask.steered` (text and method).
Web UI and `capataz chat`: `/corrigir <text>` (or `/corrigir @<subtask> <text>`); CLI: `capataz steer <jobId>
[--subtask <sid>] "<text>"`; MCP: `capataz_steer_job`.

The job state has `status` (`planning`, `planned`, `running`, `completed`, `failed`, `cancelled`), `plan`,
`addedDependencies`, `planAttempts`, `subtasks[]` (`status`: `pending`, `queued`, `running`, `verifying`,
`succeeded`, `failed`, `skipped`, `cancelled`, plus `taskId`, `branch`, `commit`, `tokens`, `costUsd`,
`durationMs`, `reason`), `tokens` (lead + workers), `leadCostUsd`, `workerCostUsd`, `estimatedCostUsd`,
`durationMs`, `reason`, `completedSubtasks`, `decision`, `noChanges`, `partial` (also on each subtask), `contextCut`
and `behind` (see "Conversation context", "Partial delivery" and "Remote behind warning"; the items of `GET /jobs` have
the last three too).

**Events.** The job stream (id = job id) has `job.created`, `plan.requested`, `plan.replan`, `plan.early_dispatched`,
`plan.early_discarded`, `plan.created`, `plan.rejected`,
`subtask.scheduled`, `subtask.skipped` and one terminal `job.completed` / `job.failed` / `job.cancelled`.
Each subtask also writes the usual task events (`task.created` ... `task.completed`) in its own stream, tagged
with `jobId` and `subtaskId`. `worker.finished` carries `estimatedCostUsd` (DSH, from the price table).
In the job SSE the `id:` is the **global** event id, so `Last-Event-ID` resumes across all streams. A durable frame is
`{jobId, taskId, subtaskId, id, seq, type, occurredAt, payload}`; a live one (worker output, no id) is
`{jobId, taskId, subtaskId, type, occurredAt, data}`. The stream closes after the job's terminal event.

**Configuration.**

| Setting | Default | Meaning |
|---|---|---|
| `Capataz:SubtaskTimeoutSeconds` | `900` | Time limit of one worker run |
| `Capataz:Dsh:Executable` | `dsh` | Resolved through `PATH`/`PATHEXT` |
| `Capataz:Dsh:MaxSteps` | `80` | Step limit; the process tree is killed beyond it (see "Step limit" below) |
| `Capataz:Dsh:CheckBalance` | `true` | Reads the DeepSeek balance (`GET BalanceUrl` with the key in `ApiKeyVariable`, default `DEEPSEEK_API_KEY`) before offering or starting dsh. An empty account (`is_available: false`, every `total_balance` at or below `MinBalance`, or HTTP 402) excludes dsh with `no_balance`, even when named by the request, and a run already assigned fails at once as out of credit. Without a key or on a failed reading nothing changes. Kept for `BalanceCacheSeconds` (120) |
| `Capataz:Dsh:Price:*` | 0.003 / 0.15 / 0.60 | USD per million tokens: `CachedInputPerMillion`, `InputPerMillion`, `OutputPerMillion` |
| `Capataz:Dsh:Price:PeakMultiplier` | `2` | Applied inside `PeakWindowsUtc` (`["01:00-04:00","06:00-10:00"]`) on `PeakDays` (Mon-Fri), UTC |
| `Capataz:Lead:Executable` | `claude` | The planner CLI (uses your Claude login, not an API key) |
| `Capataz:Lead:Lean` | `true` | Adds `--safe-mode` (smaller context, cheaper); set `false` if your login fails in safe mode |
| `Capataz:Lead:Model` | `sonnet` | Passed as `--model` on the first planning attempt; an alias (`sonnet`) or a full model id (`claude-sonnet-5-5`) |
| `Capataz:Lead:Effort` | `low` | Passed as `--effort` when set |
| `Capataz:Lead:EscalationModel` | `opus` | Model used from the 2nd planning attempt on |
| `Capataz:Lead:MaxTurns` | `15` | `--max-turns` (0 = no limit); hitting it is a clear error ("lead hit max turns") |
| `Capataz:Lead:ReplanOnMaxTurns` | `true` | After an attempt hits `MaxTurns`, one more attempt per job is told to answer without exploring (`plan.replan`) |
| `Capataz:Lead:MaxBudgetUsd` | `2.00` | `--max-budget-usd` of one planning call (null or 0 = no cap). Plans cost US$ 0.05 to 0.50 on Sonnet, so it only stops a runaway call |
| `Capataz:Lead:ReusePlans` | `true` | Reuses the plan of an earlier job with the same request, repository, base commit, schema version, allowed workers and lead model (`plan.created` with `reusedFrom`) |
| `Capataz:Lead:ReusePlanDays` | `7` | How far back a plan can be reused from |
| `Capataz:Lead:Primer` | `false` | Claude lead only: send the stable part of the prompt (rules, format, repository map) once in a persisted primer session per commit and flags, and fork it (`--resume <id> --fork-session`) for each plan, so the prefix is read from the prompt cache. Measured on 10/12/2026: a fork read 49 056 cached tokens and wrote 22, while a fresh call with the same text wrote 25 487. The job that creates the primer pays for it; a lost session falls back to a plain call |
| `Capataz:Lead:PrimerTtlMinutes` | `50` | How long a primer is reused; keep it under the prompt-cache lifetime |
| `Capataz:Lead:Provider` | `claude` | `claude`, `codex`, `dsh` or `gemini` |
| `Capataz:Lead:Fallback` | `codex` | Lead used when the budget refuses the Claude call (or when Gemini key is unavailable); unset = no fallback |
| `Capataz:Lead:EscalationProvider` | unset | Provider used from the 2nd planning attempt onwards (or immediately when `EscalatePriorFailure` is on and a direct job failed), e.g. `claude` when `Provider` is `dsh`, `codex` or `gemini` |
| `Capataz:Lead:EscalatePriorFailure` | `true` | Starts on `EscalationProvider` when planning a job that already failed a direct run |
| `Capataz:Lead:CodexModel` | unset | Passed as `-m` to the Codex lead |
| `Capataz:Lead:GeminiModel` | unset | Model override for the Gemini lead (defaults to `Capataz:Gemini:Model`) |
| `Capataz:Lead:GeminiGoogleSearch` | `true` | Enables Google Search grounding inside the Gemini lead. Off in `config/base.json`: a free key answers 429 to every request with it |
| `Capataz:Lead:WebResearch` | `false` | Runs a pre-plan web research step via Gemini Google Search when a prompt mentions external APIs/SDKs/versions |
| `Capataz:Lead:WebResearchMaxChars` | `4000` | Maximum characters kept from external web research in the lead prompt |
| `Capataz:Lead:RepoMap` | `true` | Sends a map of the repository files (at the base commit) in the lead prompt, so it explores less |
| `Capataz:Lead:RepoMapMaxChars` | `12000` | Size limit of the map (cut with `... (+N files)`) |
| `Capataz:Lead:RepoMapSymbols` | `true` | When the file list fits, adds a "Public symbols" outline (C#, TS/JS, Python, Go, Rust): per file, one line per public declaration with its signature (body cut, one line, at most 160 chars; C# also lists public methods). Files are ranked by how often other files cite them; a file whose signatures do not fit the remaining budget falls back to its symbol names only |
| `Capataz:Lead:AutoSkipPlan` | `true` | With the router disabled, a local classifier decides whether to skip the plan when the request does not say |
| `Capataz:Lead:PlanSkipSignals` | `false` | Adds two signals to the plan-skip classifier: a known project (at least `KnownProjectMinJobs` approved jobs in the last `KnownProjectDays` days) and a request that adds no dependency. On: a short change skips the plan only when both also fire, and then even when `Router:PlanForCheapWorkers` would plan it. The signals are recorded either way in `decision.planSignals` |
| `Capataz:Lead:KnownProjectMinJobs` | `5` | Approved (completed) change jobs a repository needs to count as known |
| `Capataz:Lead:KnownProjectDays` | `90` | How far back approved jobs count |
| `Capataz:Lead:Explorer` | unset | Worker (e.g. `codex`) of a read-only exploration before the lead of a planned job; its handoff goes into the lead prompt. Unset = off |
| `Capataz:Lead:ExplorerTrialRate` | `1` | Share (0 to 1) of the planned jobs that run the explorer, drawn and recorded in `explorerTrial` (1 = always, 0 = never) |
| `Capataz:Lead:ExplorerTimeoutSeconds` | `240` | Time limit of the explorer run |
| `Capataz:Lead:ExplorerMaxHandoffChars` | `4000` | Longest explorer handoff put into the lead prompt |
| `Capataz:Lead:ExplorerSingleShot` | `true` | When `Explorer` produces a handoff, runs the 1st lead attempt without tools (`--tools ""`) using the handoff and file excerpts; falls back to tools on retry |
| `Capataz:Lead:ExplorerMaxContextChars` | `24000` | Maximum characters of file excerpts attached from the explorer's `files` list for single-shot planning |
| `Capataz:Lead:EscalateSkipPlanFailures` | `true` | A failed job without plan (with `escalateOnFailure`) is rerun as a planned job |
| `Capataz:Lead:TimeoutSeconds` | `300` | Time limit of one planning call |
| `Capataz:Lead:GeminiFreeTimeoutSeconds` | `60` | Limit of one plan on free Gemini models when there is a `Fallback` (overloaded, they stay silent for minutes); `0` = `TimeoutSeconds`. With free models and a `Fallback`, when `Gemini:Model` cannot answer a simple task is planned by `Gemini:RouterModel` and any other goes to the `Fallback` |
| `Capataz:Lead:StreamPlan` | `false` | Starts root subtasks while the Claude lead is still writing the plan, and reconciles them with the final plan (`plan.early_dispatched`, `plan.early_discarded`; see the job flow) |

**Cheaper lead.** Planning is most of a job's cost, so the lead defaults to Sonnet with medium effort, and Opus is
used only for retries. With `Provider = claude`, `Fallback = codex` keeps jobs planning when the Claude budget refuses
the call (`plan.requested` records which lead ran). With the router disabled, the classifier (`AutoSkipPlan`) skips the
plan for short, single-action requests (up to 300 characters, no list markers, no broad-change words such as rename, refactor,
migrate, "whole project", "and then", at most 2 files cited). With `PlanSkipSignals` on, it also needs a known
project (enough approved jobs in the repository, counted from the event log and cached for 5 minutes) and a request that
adds no dependency (`npm i`, `dotnet add package`, `pip install`, "add the X library", "adicionar dependência"...); the
same three signals then let a change routed to a cheap worker run without the plan the cheap-worker rule would add. Every
routed change records the signals (`decision.planSignals`: `shortPrompt`, `knownProject`, `approvedJobs`,
`noNewDependency`), so the lead trial (`Router:PlanTrialRate`) measures them before the option is turned on. A change job skipped this way, run directly by the
router, or sent with `skipPlan: true` and `escalateOnFailure: true`, that fails is escalated: Capataz creates a new planned job linked to it
(`escalatedTo` / `escalatedFrom`), passing the failure reason and the last output lines to the lead. When the router
had chosen the workers, the new job uses the default ones (`dsh`, `codex`) without its model or effort.
`capataz stats` prints a lead line: plans (Codex plans counted apart and not as Claude calls), average turns, cache
read/write tokens and plans by model.

**Step limit.** When a DSH worker hits `Capataz:Dsh:MaxSteps` after changing files, the partial work is committed and
verified as usual. If verification passes, or there is no command to run, the subtask succeeds with the warning
`step limit reached: partial work delivered` (`warning` on the subtask, the job and the job list; shown by the CLI and
the Web UI). If verification fails or nothing changed, the subtask fails with `max_steps: ...` and goes through the
repair and escalation ladder below; partial work stays on the branch.

**Resume.** A job that is running when the server stops is marked `failed` (`interrupted`). `POST /jobs/{id}/resume`
(`capataz resume <id>`, or the **Retomar** button in the Web UI) runs it again in the same job: it writes `job.resumed`,
reuses the saved plan (no new lead call) and keeps every subtask whose branch still points at its commit; the rest
start over, after their leftover branches (and a half-built integration branch) are deleted. A job interrupted before
its plan was ready is planned again. Only jobs interrupted by the server can be resumed (`409` otherwise).

**Nothing is done twice.** The key of each step that changes git is written into git itself, so a crash between the step
and its event does not repeat it:

- **Subtask commit:** it carries the `Capataz-Task` and `Capataz-Subtask` trailers, so a commit with those trailers whose
  task was verified is kept on resume even when its `succeeded` event never landed.
- **Merge into your branch:** its message carries `(Capataz job <id>)`. A merge of the same job whose merged side has the
  same files as the branch is not made again: the merge answers `merged` with the earlier commit. This covers the
  rebuilt integration branch of a resumed job: another commit with the same files.
- **Push:** it is already idempotent in git, since pushing a commit the remote has changes nothing.

**Limitations.** Parallel subtasks must not touch the same files; the validator serializes them when the lead declares it,
but an undeclared overlap fails the dependent subtask with a merge conflict. Costs are estimates: the lead's
cost is what the CLI reports, a DSH cost comes from the configured price table.

**Acceptance (2026-11-24, details in [docs/M2a-acceptance.md](docs/M2a-acceptance.md)).** Real lead and real
DSH workers on the M0 test repo: planning only cost US$ 0.41 with the default lead and US$ 0.16 with
`Lead:Lean=true` (same quality, 27 s versus 29 s). A real job (lean lead, 2 parallel DSH subtasks, `dotnet build`
as verification) completed in 55 s for US$ 0.147 (lead 0.143, DSH 0.004), left two `capataz/job-*` branches and
peaked at 121.6 MB for the server and about 800 MB for the whole process tree (sampled). 101 tests pass.
(The DSH `final` line with `reason` as an object is parsed since M2b.)

## M2b: integration, job verification, repair and escalation

After every subtask succeeds (and the job is not `planOnly`), Capataz does the rest without asking the lead to
review anything: **the tests are the judge**.

1. **Integrate.** A branch `capataz/job-{8 hex}/integration` is created from the base commit in its own
   worktree and the subtask branches are merged into it in plan order (`integration.started`,
   `integration.merged` or `integration.conflict`). Your branch and the repo's main are never modified;
   the delivery is the integration branch plus its diff.
2. **Verify.** The job's `testCommand` runs on the integration commit in a clean worktree, with a timeout
   (`job.verify.started` / `job.verify.finished`).
3. **Repair ladder.** A subtask whose build fails or that changed nothing and gave no answer, a merge conflict or a failing job
   test is repaired in a worktree at the failing point: rung 1 is a cheap worker (default: the one that failed)
   for `Rung1Attempts` tries (never `claude`: that goes straight to rung 2), rung 2 is the `ClaudeWorker` (`claude -p`, file tools confined to the worktree, no
   shell) for `Rung2Attempts` tries, at most `MaxClaudeCalls` per job. The backend commits and re-runs the same
   check; the worker only edits (`repair.started`, `repair.finished`, `escalation.started`).
4. **Outcome.** Success: `job.completed` with `integrationBranch` and `integrationCommit`. Otherwise
   `job.failed` with `failureKind: "needs_human"`, the last test output, and all branches preserved.

| Method | Path | Result |
|---|---|---|
| `GET` | `/jobs/{id}/diff` | `text/plain`, `git diff {baseCommit}..{integration branch}`; `404` without an integration branch, `409` while the job runs |

The job state adds `integrationBranch`, `integrationCommit`, `suggestedMergeCommand` (`git merge <branch>`, only
when completed), `lastTestOutput`, `failureKind` and `costByRole` (`lead`, `workers`, `escalation` = Claude
worker, `repair` = rungs 1 and 3); `estimatedCostUsd` is their sum. The `ClaudeWorker` is also registered as the `claude`
worker, but the lead only gets it when you list it in `allowedWorkers`.

| Setting | Default | Meaning |
|---|---|---|
| `Capataz:Repair:Rung1Attempts` / `Rung2Attempts` | `1` / `1` | Attempts per rung |
| `Capataz:Repair:MaxClaudeCalls` | `2` | Claude repair calls per job |
| `Capataz:Repair:Rung1Worker` | unset | Rung-1 worker; default is the worker being repaired |
| `Capataz:Repair:JobVerifyTimeoutSeconds` | `900` | Time limit of the job-level test run |
| `Capataz:Repair:OutputTailLines` | `60` | Failure output lines given to the repairer |
| `Capataz:Repair:DelayCostUsd` | `0.02` | Cost (US$) of the time a failed rung-1 attempt wastes, in the expected-value rule of rung 1 |
| `Capataz:Repair:RaceAfterRung2` | `false` | Race two workers of different model families on a subtask the escalation could not repair |
| `Capataz:Router:Bandit:Pacing` / `PacingEta` / `LambdaMinPerUsd` | `false` / `0.5` / `0.1` | Daily pacing of the bandit's cost weight to the money budget |
| `Capataz:Router:Bandit:KnnPrior` / `KnnK` / `KnnMaxWeight` / `KnnMinSimilarity` | `false` / `10` / `3` / `0.2` | Contextual prior of the bandit from the most similar past tasks (see "Bandit kNN prior") |
| `Capataz:ClaudeWorker:Executable` / `Model` / `Lean` / `TimeoutSeconds` | `claude` / `sonnet` / `true` / `600` | The `claude` worker (direct jobs and escalation) |
| `Capataz:ClaudeWorker:MaxBudgetUsd` | unset | `--max-budget-usd` for each `claude` worker run; a run stopped by it ends like a step limit (partial work kept, verification decides; `StuckOrMaxSteps`, no health penalty), never as a billing failure |

**Acceptance (2026-11-24, [docs/M2b-acceptance.md](docs/M2b-acceptance.md)).** 144 tests pass (3 real-CLI tests
skipped without `CAPATAZ_REAL=1`). Real runs: happy path with real lead and DSH completed in 57 s for US$ 0.245;
a repair that escalated to the real `ClaudeWorker` completed in 14 s (US$ 0.017 for the escalation); cancelling a
real DSH subtask left no live child process and no worktree. Peak RAM was not measured reliably.


## M3: CLI, Web UI, budget and single binary

`capataz.exe` is one self-contained file (about 107 MiB; `dotnet publish src/Capataz.Server -c Release -r win-x64`).
`capataz serve` runs the server; any other subcommand is the CLI, talking to `CAPATAZ_URL` (default
`http://127.0.0.1:5317`). `run` starts `serve` in the background when nothing answers `/health`.

**Update and restart.** `scripts/Update-Capataz.ps1` publishes `capataz.exe` and `capataz-desktop.exe` into the
installed folder (default `%LOCALAPPDATA%\Programs\Capataz`) and restarts what was running: it stops the server
(`POST /admin/stop`) and the desktop app (`--quit`), then starts the desktop app again if it was open, or
`capataz.exe serve` in the background otherwise, and waits for `/health`. If the publish fails, nothing is stopped.
With a job still running it asks first, since a restart marks the job `interrupted` (resume it with
`capataz resume <id>`). `-RestartOnly` restarts without publishing, and `-Force` skips the question. Publishing over
a running exe works because `Directory.Build.targets` renames the old one to `<name>.exe.old-<ticks>` first.

Without a checkout, `-FromRelease` installs the release package instead of publishing: it takes the newest release (or
`-Version <tag>`, or a local `-ZipPath`), checks that it contains `capataz.exe`, and only then replaces the files.

`capataz update` does the same without closing a terminal (from the checkout when there is one, else from the release
package; on Linux only from the package, with `install.sh`): it asks the running server (`POST /admin/update`, loopback
only) to launch the updater **detached**, and the desktop tray menu has "Atualizar e reiniciar". The updater is a child
of the server, not of the job that asked, so it survives the server stopping; it also publishes before stopping the
server, so a failed build leaves it running. By default it waits for the running jobs to finish and then updates (the
CLI returns at once; `--wait` follows the restart); `--now` does not wait, `--status` prints the last run. The progress
goes to `<DataDirectory>\update-status.json`, the log to `<DataDirectory>\logs\update.log`, and the checkout and install
folder used last time to `<DataDirectory>\update.json` (overridable with `--repo` and `--install-dir`).

**NuGet package ID.** For a future `dotnet tool`, the ID is `Capataz` (command `capataz`). On 2026-12-09 it was free
on NuGet.org, and so were `Capataz.Cli`, `Capataz.Tool` and `dotnet-capataz` (the fallbacks, in that order). Nothing
is published there yet.

**Release packages.** `scripts/Pack-Capataz.ps1` builds both packages into `artifacts/package`. The version is the
`<Version>` of `Directory.Build.props`; pushing the matching tag (`v<version>`) runs `.github/workflows/release.yml`,
which runs the tests and publishes them as a pre-release.

| Command | What it does |
|---|---|
| `capataz run "<request>"` | Job in the current repo. Options: `--test`, `--build`, `--workers a,b`, `--plan-only`, `--plan` (force the lead), `--skip-plan` (no lead, one subtask), `--question` (read only), `--change` (change files), `--model`, `--effort` (see "Router"), `--base`, `--worker <name>` (single task, M1 flow), `--include-uncommitted`, `--force-claude`, `--race <2|3>` (see "Race, context routing and reproduction"), `--repro` / `--no-repro`. Command line beats `.capataz.json` (`testCommand`, `buildCommand`, `workers`, the latter restricting the router's choice); with neither giving a command, the project's commands are detected. Without a test command the job ends `completed (unverified)` with a warning. Exit 0 only if the job completed (plan-only: planned), 1 on failure or cancel, 2 on usage error |
| `list`, `status [id]`, `diff <id>`, `cancel <id>` | Inspect and control jobs |
| `review <id> <correct\|wrong\|partial> [--note <text>]` | Record your check of an approved job (also `certo`, `errado`, `parcial`); see "False green" under Telemetry |
| `stats [--from --to]`, `budget` | Cost by role and worker, approval rate, routes; this month's budget |
| `stats --advisor [--from --to]` | Agreement of the rule advisor with the choices made (see "Rule advisor") |
| `stats --trajectory [--from --to]` | How the early-escalation rule would have fired on past runs (see "Trajectory early escalation") |
| `doctor` | Checks git, codex, dsh and claude (version, flags, and only whether a login or key exists; for claude, `claude auth status` when the CLI has it: logged in or not, method and plan, never the account) |
| `stop` | `POST /admin/stop` |
| `restart [--wait\|--now]` | `POST /config/apply`, so the server reads the edited config; follows `/health` and prints the new pid. `--wait` (default) waits for the running jobs, `--now` does not. Starts the server when none is running |
| `update [--repo <path>] [--install-dir <path>] [--now] [--wait] [--status]` | Publishes this checkout (Windows), or without one installs the newest release package, and restarts (see "Update and restart"). Without a server it runs the updater directly |
| `desktop [--job <id>] [--hotkey <keys>] [--tray]` | Opens the desktop app (Windows; see "Desktop app") |

`--include-uncommitted` snapshots tracked and untracked (not ignored) files into a temporary commit built with a
temporary index, without touching your worktree, index or branches.

The Web UI is served at `/` from files embedded in the exe: projects (with search, attention inbox and collapsible
groups) and their sessions in the sidebar, open sessions as tabs, flexible workspace layouts (`Foco`, `Split`,
`Spotlight`, and `Grid` up to 6 panes side by side via Shift-click or the grid button), a live **Quadro** (`#/quadro`),
a `Ctrl+K` command palette, side-by-side/unified diff review with syntax highlighting, queued follow-up prompts,
themes (see "Interface" below), and live plan/subtask/diff/merge/resume controls. Groups are saved in `ui-state.json`
under the data directory (`GET`/`PUT /ui/groups`). It is written in Preact + TypeScript in
`src/Capataz.Web` and **the built files are committed** in `src/Capataz.Server/wwwroot` (fixed names `app.js`,
`app.css`), so building the exe needs no Node. To change the UI: `cd src/Capataz.Web && npm install --include=dev`,
`npm run dev` (Vite on :5173, proxying the API to a server on :5317) and `npm run build` to refresh `wwwroot`.
`npm test` runs the unit tests (Vitest, in `src/Capataz.Web`) and `npm run typecheck` the types. The chat shows the activity of each
subtask as a timeline (actions, test cards, failures) built from `tool.call` events, with the raw output in a separate Console.
To check it by eye without touching your data, seed a throwaway data directory with `UiDemoSeeder` (a test that does nothing unless
`CAPATAZ_UI_SEED` and `CAPATAZ_UI_REPO` are set): it writes a running job, a finished one, one with a failed test, an old one with only the
raw log and one with 2,000 calls, and lists their ids in `seeded.txt`. Start the server on it with `Capataz__DataDirectory=<dir>` and
`Capataz__Port=<other port>`; `UiCapture` takes the screenshots.
The server answers only to the hosts `127.0.0.1`, `localhost` and `[::1]` (421 otherwise).

New routes: `GET /health`, `GET /jobs?limit=`, `GET /stats?from=&to=`, `GET /stats/advisor?from=&to=`, `GET /budget`, `POST /admin/stop`.

**Subscription usage.** `GET /usage` returns one entry per usage source: Claude, Codex, Antigravity (one per model
group), the Gemini free tier, OpenRouter, DeepSeek, your own usage meters and monthly spending. It never waits for a
network or process read: it returns the last reading (`checking: true` before the first one) and refreshes in the
background; a source that fails reports `error`. The sidebar draws those entries as icons, with an alert from 75% used.
In Settings, "Limites e cotas" > "Ícones de uso" sets each icon to automatic, always or never and changes the order
(stored in this browser only); the statistics screen keeps listing everything. Other providers can be shown with
usage meters (an HTTP endpoint or a command), see [docs/config.md](docs/config.md#usage-meters).

The subscription routes remain: `GET /claude/usage` (`claude -p "/usage"`, no model call), `GET /codex/usage`
(`codex app-server`, `account/rateLimits/read`, no model call) and `GET /antigravity/usage` (`agy usage --json`, no
model call), all in the same format (`{ windows, fetchedAt, error }`) and cached for a minute. If the Claude call ever
reaches a model, the server stops asking until the next restart. A failed read keeps the last windows and reports
`error`. DSH has no subscription quota; its DeepSeek balance appears in `GET /usage`.

**Web UI endpoints.** The screen remembers folders and per-project commands in `<DataDirectory>/ui-state.json`
(never in your repository).

| Method | Path | Notes |
|---|---|---|
| `GET` | `/jobs?repo=<path>&limit=` | `repo` filters by repository (case-insensitive, `\` and `/` equal, trailing slash ignored); each item also has `reason`, `failureKind` and `skipPlan` |
| `POST` | `/jobs/{id}/discard` | Deletes the integration and subtask branches of a finished job: `200 { "deleted": [...] }`, `404` unknown, `409` still running. Never touches your branch |
| `GET` | `/ui/folders` | `{ "last", "recent" }` (up to 10, most recent first) |
| `POST` | `/ui/folders` | Body `{ "path" }`; returns the project info (`path`, `name`, `isRepo`, `testCommand`, `buildCommand`, `configured`, `commandSource`: `config`, `saved`, `detected` or `none`). Only a git repository is remembered; anything else answers `200` with `isRepo:false` |
| `GET` | `/ui/remote?path=` | `200 { "behind": { "upstream": "origin/main", "remoteCommit": "<sha>" } }`, or `{ "behind": null }` when there is nothing to warn about (see "Remote behind warning") |
| `GET` | `/ui/project?path=` | Project info without remembering the folder. Commands come from `.capataz.json`, else from `ui-state.json`, else from detection (.NET, Node, Python, Rust, Go), which is then saved |
| `PUT` | `/ui/project` | Body `{ "path", "testCommand", "buildCommand" }`; saves to `ui-state.json`; both commands are optional (empty test = no tests). `400` if the path is not a repository |
| `POST` | `/ui/pick-folder` | Opens a folder dialog on the server machine (Windows only): `200 { "path" }`, `204` cancelled, `501` no dialog available (type the path), `403` if the request is not from loopback |
| `GET` | `/ui/browse?path=` | Subfolders for the project picker: `{ "path", "parent", "isRepo", "entries": [{ "name", "path", "isRepo" }] }`; without `path`, the user folder and drives. `404` unknown folder, `403` if the request is not from loopback |
| `GET` | `/ui/repos` | Git repositories next to the recent projects and in the usual places under the user folder (one level deep); `403` if the request is not from loopback |
| `GET` | `/ui/workers` | Registered workers from `WorkerCatalog` ordered by `costRank`: `[{ name, description, billing, costRank, direct, needsPlan, answersInPlace }]` |

### Projetos e sessões (Workspaces)

O Capataz implementa **Projetos** (conhecidos como Workspaces no backend, estilo Claude/ChatGPT Projects) para organizar trabalho em múltiplas frentes no mesmo repositório.

**Conceitos:**
- **Projeto (Workspace)**: contêiner persistente com contexto compartilhado (instruções vivas, caminhos do repo, notas e arquivos externos), política de memória (`inherit` vs `project_only`) e defaults operacionais (branch base, worker/model padrão, comandos de teste/build, auto-merge).
- **Repositório (repoPath)**: pasta git vinculada opcionalmente a um projeto; vários projetos podem apontar para o mesmo repositório.
- **Sessão (Thread)**: histórico isolado de conversa, worktree e branch; pertence a zero ou um projeto.

**Endpoints REST:**
- `GET /workspaces?includeArchived=false` — lista projetos com contagem de sessões ativas e itens de contexto
- `POST /workspaces` — cria projeto (`201` + detalhes)
- `GET /workspaces/{id}` — detalhes do projeto com itens de contexto
- `PUT /workspaces/{id}` — atualiza nome, descrição, repo, branch base, instruções, `instructionsMode`, `memoryMode`, defaults e `archived`
- `DELETE /workspaces/{id}` — exclui projeto; sessões vinculadas ficam soltas (`WorkspaceId = null`)
- `POST /workspaces/{id}/context` — adiciona item `repo_path`, `note` ou `file`
- `DELETE /workspaces/{id}/context/{itemId}` — remove item de contexto
- `POST /workspaces/{id}/files` — anexa um arquivo de texto/markdown como item de contexto `file`
- `POST /workspaces/{id}/instructions/refresh` — sintetiza uma nova versão das instruções com IA (`forceApply` opcional)
- `POST /workspaces/{id}/instructions/accept` — aplica a proposta pendente como instruções ativas
- `POST /workspaces/{id}/instructions/discard` — descarta a proposta pendente e mantém as instruções atuais
- `POST /workspaces/{id}/instructions/revert` — restaura a versão anterior (`previousInstructions`) como proposta
- `GET /threads?workspaceId=&includeArchived=false` — lista metadados de sessões
- `PATCH /threads/{rootId}` — atualiza `workspaceId` (ou `clearWorkspace: true` para solta), `title`, `pinned`, `archived`; registra `movedFromWorkspaceId` ao mover
- `POST /threads/{rootId}/split` — gera `ThreadSplitSeed` com resumo da conversa (~4k chars), `workspaceId`, `repoPath`, `suggestedBaseRef`
- `POST /jobs` — aceita `workspaceId` opcional no corpo

**Instruções vivas (`instructionsMode`):**
- `manual`: só muda quando você edita as instruções no Hub (ou via `PUT /workspaces/{id}`)
- `suggest`: a IA propõe novas instruções ao final de cada sessão; a proposta fica em `pendingInstructions` e você aprova (Aplicar) ou Descarta no Hub
- `auto`: a IA atualiza e aplica as instruções sozinha ao final das sessões, mantendo `previousInstructions` para Reverter

Campos de suporte: `pendingInstructions`, `pendingInstructionsReason`, `pendingInstructionsAt`, `previousInstructions`,
`instructionsUpdatedAt` e `jobsSinceInstructionsUpdate`. O botão **Atualizar com IA** dispara `instructions/refresh`
imediatamente, sem esperar o fim de uma sessão.

**Isolamento de memória (`memoryMode`):**
- `inherit` (padrão): sessões leem memórias globais do repo + memórias do próprio projeto
- `project_only`: sessões leem **apenas** memórias criadas dentro deste projeto (isolamento total)

**Web UI:**
- **Project Hub** (`#/projeto/<id>`): composer ancorado, abas Instruções/Conhecimento/Configurações, lista filtrável de sessões (Ativas/Fixadas/Arquivadas)
- **Instruções**: seletor de modo (Manual/Sugerir/Automático), botão **Atualizar com IA**, banner **Proposta pendente** com Aplicar/Descartar e botão Reverter
- **Conhecimento**: formulário de nota/caminho, upload de arquivo externo (Markdown/texto/código) e colagem de texto como arquivo
- **Sessões**: títulos automáticos gerados por IA ao criar a sessão (`ThreadTitleGenerator`)
- **Sidebar** (3 zonas): Atenção → Projetos (colapsáveis, com `+` para nova sessão) → Sessões soltas (sem duplicação: sessões em projetos saem da lista solta)
- **Drag-and-drop**: arraste sessão sobre projeto (auto-expand 500 ms) ou zona solta
- **Menu `...` na sessão**: Renomear, Mover para projeto…, Fixar/Desafixar, Arquivar, Separar
- **Pane header**: badge do projeto (abre Hub) + aviso "Movida de X" quando aplicável
- **Composer `/separar`**: bifurca a sessão atual criando nova com resumo de contexto (`POST /threads/{rootId}/split`)
- **CommandPalette (`Ctrl+K`)**: Novo projeto, Abrir projeto…, Mover sessão atual para projeto…, Separar sessão atual

### Interface

- **Sessão única**: conversa e código acontecem na mesma sessão. A pasta fica no topo do painel e pode ser escolhida,
  trocada ou tirada; a troca vale na próxima mensagem e só é aceita sem entrega pendente (faça o merge ou descarte antes).
  Sem pasta, a sessão é só conversa.
- **Lista de sessões**: por estado (Sua vez, Rodando, Fixadas, Recentes) ou por projeto.
- **Modos** (menu no composer): `Auto`, `Só conversar`, `Alterar`, `Só planejar`, `Planejar e executar`, `Sem plano`.
  `Só conversar` é uma trava e continua ligado depois do envio; os demais modos de turno voltam a `Auto`.
- **Atalhos**: `Ctrl+K` paleta de comandos; `Ctrl+B` recolhe ou mostra a lista de sessões; `Ctrl+.` mostra só a conversa
  (e volta).
- **Temas** (Configurações, Aparência): Prumo (padrão), Cal (claro), Planta, Slate, Dracula ou Meu tema (seis cores,
  com importação e exportação em JSON). Também dá para trocar as fontes, o tamanho do texto (12 a 18) e a densidade.
- **Painel da direita** (por sessão): abas Diff, Atividade, Decisões, Contexto, Equipe e Documento, conforme o que a
  sessão tem. Fecha com `Esc`; em telas de celular ocupa a tela inteira.
- **Documentos e anexos**: arquivos de texto podem ser anexados à mensagem (até 40.000 caracteres somados); arquivos
  do projeto e respostas longas abrem no painel, onde podem ser lidos e editados.
- **Projetos**: frases prontas na tela vazia preenchem o composer (não enviam) e são editadas nas configurações do
  projeto.
- **Exportar conversa (.md)**: no menu da sessão e na paleta de comandos, com todos os turnos.

**CLI (`capataz` / `capataz mcp`):**
- `capataz workspaces create|list|get|update|delete|context|instructions`
- `capataz workspaces list [--include-archived]`, `capataz workspaces get <id>`
- `capataz workspaces context <id> add [--kind repo_path|note|file]`
- `capataz workspaces instructions <id> refresh [--force-apply]|accept|discard|revert`
- `capataz --workspace <id> run "<prompt>"` — cria a sessão já vinculada ao projeto
- Tools MCP: `capataz_create_workspace`, `capataz_list_workspaces`, `capataz_get_workspace`,
  `capataz_refresh_instructions` (e demais operações de workspace expostas pelo servidor MCP)

**Jobs sem plano.** `POST /jobs` aceita `"skipPlan": true`: o lead não é chamado; o job recebe uma subtarefa

**Jobs without a plan.** `POST /jobs` accepts `"skipPlan": true`: the lead is not called; the job gets one subtask
(`main`) that carries the whole prompt, run by the first of `allowedWorkers` (the router's choice, or `dsh`).
Repair, integration and verification run as usual. Omit `skipPlan` to let the router decide;
`escalateOnFailure` (on by default for a change the router runs directly) reruns a failed unplanned job with a plan.
CLI: `--plan` forces the lead, `--skip-plan` skips it (and escalates on failure); they cannot be combined. The CLI
follows the planned job when the first one escalates ("Escalated to planned job <id>").

Optional `<DataDirectory>/config.json` has the same shape as `appsettings.json`.

### Configuration

The code is the only default; `config/base.json` holds only project policy (models, free-tier limits and features), no account or
provider choice. `capataz config show --origin` prints each effective key and the layer it comes from. Details in
[docs/config.md](docs/config.md).

Settings come in layers (code, base, detected, machine, env, cli), each one overriding the one below it:

1. **Base** (`config/base.json` in the repo, also embedded in the binary as a fallback): the defaults shared by every
   machine. It holds no machine paths, no `Budget.MonthlyMoneyUsd`, no `Dsh.Executable` and no API key values. A
   different base file can be pointed to with `Capataz:BaseConfigPath`.
2. **Detected**: what this machine has (Antigravity, `dsh`, Ollama reachable, API keys present, `claude` and `codex` found).
   It switches off what is missing, and gives the lead, the critic and the router a provider the machine has when theirs
   is missing.
3. **Machine** (`<DataDirectory>/config.json`): the exceptions of this machine. It wins over the other two.

Objects merge key by key, arrays and scalars replace, and `null` deletes. A list written as `[]` on a higher layer
replaces the lower list (it does not merge). The provider order is a list (`Capataz:Router:Providers`,
`Capataz:Memory:Providers`); the old `Provider`/`Fallback` and `UseOllama`/`UseOpenRouter` options still work and are
read as lists.

**Settings screen.** The web UI has a Configurações screen (sidebar, or the command palette), with its own menu in
place of the sidebar, a search over every option and a link per section (`#/config/<section>`, e.g.
`#/config/provedores`). Provedores lists the providers in use (real state, model, on/off); each row expands in place into
its options, and "Adicionar provedor" offers the integrated providers that are off. Switching one off takes it off the
list once saved, keeping its options. Changes wait in a save bar: "Salvar e aplicar" validates them, writes the machine file (the previous file is kept
as `config.json.bak-yyyyMMdd-HHmmss`) and restarts the server once no job is running; "Só salvar" writes without
restarting. Each option's "⋯" menu shows its key and the layer its value comes from, and can revert it or promote it to
the base. Sistema has "Remover exceções repetidas", which removes from the machine file what already equals the base or
the detection. API key values are never returned or shown. The endpoints are `GET /config`, `GET /config/capabilities`,
`PUT /config/machine`, `POST /config/machine/prune` and `POST /config/apply`; writes are accepted from loopback only
(remote callers get 403).

**Editing the file by hand.** An edit of `config.json` or `config/base.json` only takes effect after a restart:
`capataz restart`. While one waits, `capataz status`, `capataz doctor`, the desktop tray menu and the settings screen
say so (`configPendingRestart` in `GET /health`, which compares the content of the files with what the server started
with). A `config.json` the new server could not start with (broken JSON, a value of the wrong type) is refused with 409
and the running server stays up.

**Exceptions per machine.** Keep in `config.json` only what differs on that machine, such as
`Budget.MonthlyMoneyUsd` and `Dsh.Executable`. `capataz doctor` prints the base in use (`base:`, with its origin:
repo, embedded or override) and how many keys the machine file holds (`exceções:`).

### Conversation UI, continuation and merge

**Web UI as a conversation.** Each request is a thread: your message, then live cards (plan, subtasks, integration,
tests, delivery). The composer at the bottom takes the next message; a message written in a thread whose last job
was delivered is a **continuation**: `POST /jobs` with `continuesFrom: "<job id>"`. `repoPath` is then optional
(taken from that job) and the new job starts from the previous job's integration branch instead of `HEAD`.
The composer opens a command list with `/`: `/planejar`, `/sem-plano`, `/diff`, `/merge`, `/descartar`,
`/cancelar`, `/pergunta`, `/retomar`, `/novo` (starts a new thread). A thread is the root job plus its continuations and replanned
(escalated) jobs; `JobSummary` carries `continuesFrom`, `escalatedTo` and `integrationBranch`. Open a thread
directly with `#/job/<id>`.

### Conversation context

A continuation carries the whole thread: every earlier job reached through `continuesFrom` (a cycle is detected and
stops the walk), each with its request and the final message of every subtask, whether it was a question or a change.
`<instruction: ...>` markers and `STATUS:` lines are removed from that text. The conversation reaches every worker run
(with or without a plan, questions included), the lead and the repairs.

It is limited to `Capataz:ContextMaxChars` characters (60000). The most recent job has priority; text that does not fit
is cut, marked `[... earlier text cut]`, and the job gets `contextCut: true`, which the Web UI and the CLI show as a
warning. The router sees the last 12000 characters of the conversation, so a short request such as "go ahead" is judged
by what it refers to; a request to carry out a list with several independent items is sent to the lead (`plan: true`).
A commit message has only the subtask title and the task id: neither the prompt nor the conversation goes into git.

### Partial delivery

Each worker is asked to end its final message with `STATUS: complete` or `STATUS: partial - <what is left>` (case and
Markdown formatting are tolerated; without the line the work counts as complete). A successful subtask that reports
`partial` is delivered with `partial` set to what is left, and the job's `partial` gathers those reasons. The Web UI and
the CLI show it as a partial delivery; this is not the step-limit warning (see "Step limit"). The `STATUS` line is
removed from the displayed answer, and a message with nothing but that line is not an answer. The status of the job and
the CLI exit code do not change (a completed job still exits 0), repairs do not read the line, and partial runs are
ignored by the worker history given to the router.

### Remote behind warning

Capataz works on your local checkout, so it warns when that checkout is behind its remote. It runs `git ls-remote` for
the upstream of the current branch, without fetching, with a 5 s limit and no credential prompt, and caches the result
for 60 s. "Behind" means the remote commit does not exist locally or is not an ancestor of `HEAD`. There is no warning
without a remote or upstream, on a detached `HEAD`, offline or on any error.

It never blocks a request. The Web UI checks when you pick a folder or focus the composer and shows the warning next to
it and on the job card; the CLI (`run` and the interactive session) checks before creating the job, and `status` shows
it too. The job records it in `behind` (`{ upstream, remoteCommit }`). To check by hand, use `GET /ui/remote?path=`.

**Merge from the UI.** `POST /jobs/{id}/merge` runs `git merge --no-ff` of the job's integration branch into the
branch checked out in your repository. It is the only action that changes your branch; it runs when you ask
(button "Merge" after a confirmation, or `/merge`) or through the automatic merge below. Answer `{ status, branch, commit, message }`: `200` when
`merged`; `404` `not_found`; `409` for `not_finished` (job still running), `no_integration` (no integration
branch), `dirty` (tracked files with uncommitted changes; untracked files are ignored), `detached` (detached HEAD)
and `conflict` (the merge is aborted and the repository is left as it was, the message lists the files). One merge
runs at a time. Every commit Capataz writes (subtasks, repairs,
integration, `--include-uncommitted` snapshot and merge) uses the git identity configured for the repository; without
one, the fallback `Capataz <capataz@localhost>` is used.

**Automatic merge.** Off by default; turn it on per project ("Merge automático" in the project commands, or
`autoMerge` in `PUT /ui/project`). A job is then merged as soon as it ends if it has a test command that passed, nothing
was reported `partial`, no worker hit the step limit and the diff review (when it ran) approved it. It also requires the
checked-out branch to still have the files the job started from, so what lands is what was tested and earlier unmerged
work of the thread does not go along. Otherwise it is left for you. The job records the outcome in `autoMerge`
(event `job.automerge`).

**Carrying out a plan.** A follow-up such as "agora execute o plano" is sent to the lead, unless the request sets
`skipPlan` or `question`. So is a short go-ahead that points back at the previous answer ("pode fazer as 3", "faz
tudo", "vai com o recomendado") when that answer lists at least 3 numbered steps, phases or waves. Such a job has
`executesPlan: true`, and its lead plans in parallel waves instead of using the fewest subtasks: it covers every step of
the plan, splits phases by disjoint files (up to 5 subtasks per wave, a longest chain of 3), puts shared contracts in a
first subtask and the registration files (DI, routes, project files) in one final integration subtask. A continuation
also takes the project's test and build commands when it has none to inherit.

**Interactive CLI.** `capataz` with no arguments in a terminal opens a session (it starts the server in the
background if needed and uses the folder's `.capataz.json` or detected commands). Text without `/` creates a job;
if the previous job was delivered, it continues it. Job events stream live; Ctrl+C stops following (the job keeps
running), twice at the prompt exits. Commands: `/status [id]`, `/diff [id]`, `/merge [id]`, `/descartar [id]`,
`/cancelar [id]`, `/planejar [text]` (next request goes through the lead), `/pergunta [text]` (next request is a question), `/alterar [text]` (next request changes files), `/novo` (next request does not continue
the previous one), `/jobs`, `/stats`, `/budget`, `/ajuda`, `/sair`. Without an id, commands act on the last job.
Piped input or redirected output does not open the session (the usual usage error appears).

### Router

You only need to write the request. Before creating a job the server asks a router (`claude -p --model haiku` with a
JSON schema, no tools, 30 s timeout) whether it is a **question** (read only) or a **change**, which worker runs it
(`dsh`, `codex` or `claude`), the model and effort, and whether it needs a plan.

- **Explicit fields win** (`question`, `skipPlan`, `allowedWorkers`, `model`, `effort`); the router only fills what is
  missing. It does not run with `planOnly`, when disabled, or when `question`, `skipPlan` and `allowedWorkers` are
  all given.
- **Candidates** are `allowedWorkers`, or `dsh`, `codex` and `claude`, minus those out of quota when the request does
  not fix the workers (see "Quotas and history"). A direct job runs only the chosen worker and,
  for a change, escalates to a plan if it fails. A planned job gives the lead `dsh` and `codex` (never `claude`
  automatically); choosing `claude` always runs directly.
- **Worker by rule** (`Router:WorkerByRules`, on by default): the worker comes from the rule advisor (cheapest
  eligible worker, then quota, history and thread affinity) and is the only one offered to the router model, which only
  classifies the request: question or change, plan, confidence, and the model and effort of that worker. Quota and
  history are then left out of its prompt. A rule worker that cannot run is ignored and the model chooses as before.
- **Simple tasks:** a worker with `SimpleOnly` (`opencode`, over free models) comes first when the request is simple and
  last when it is not, whatever its `CostRank`; thread affinity does not override it. Simple means one short action
  without a new dependency and without signs of harder work (research, analysis, concurrency, security, performance, an
  issue or plan to carry out), and a follow-up that only points at the conversation ("do it") does not count. In a
  planned job the lead is told to give the simple subtasks to these workers. A failover never prefers them.
- **Model and effort:** Claude gets `sonnet` or `opus` and `low`, `medium` or `high`; Codex only an effort; DSH
  neither. They apply only to subtasks run by the chosen worker.
- **Doubt and failure:** an unsure answer becomes a question. A failed, slow or unreadable call, or one the budget
  refuses, falls back to local rules: a question, answered by `dsh`, without a plan. A failure to read quotas or
  history does not discard the router's decision.
- **Budget:** the router call and each `claude` worker run count as Claude calls. If the budget refuses a chosen
  `claude` worker, `codex` is used, or `dsh` when `codex` is not a candidate.

The job state has `decision: { question, worker, model, effort, plan, reason, source, exit }` (`source` is `haiku`,
`rules` or `advisor`; the router's cost is added to the lead cost). The Web UI and the CLI show it as one line,
`leitura|alteração · <worker>[ <model>][ <effort>] · direto|plano`, followed by ` · regras` when the local rules
decided.

**Quotas and history.** Besides the request, the router receives how much of each subscription is used and how each
worker did recently, and is asked to cite in `reason` the signal that weighed in the choice.

- **Quota:** for Claude, the most used window that is not specific to one model; for Codex, the most used of its two
  windows; `dsh` has none. A worker at `AvoidAtPercent` or more is removed from the candidates before the choice; from
  `WarnAtPercent` it stays and the router is told to prefer another. Both apply only when the request does not fix the
  workers, and nothing is removed if no candidate would be left. A request never waits for a quota: the router uses the
  last value read, which is refreshed in the background (the first read happens when the server starts). Without a
  reading, quotas play no part.
- **History:** the tasks finished in the last `HistoryDays` days, per worker, with questions and changes apart, for
  this repository and for all of them: successful runs out of the total and the median duration. A group is shown only
  with `HistoryMinRuns` runs or more. It only informs the router; the code never swaps a worker because of it.
  A success is an approved task. A failure is a rejected task, a timeout, the step limit, a change that altered nothing
  and gave no answer, or, in a job with a single subtask, a failed first job test. Cancelled and interrupted tasks,
  unexpected errors, merge conflicts, partial deliveries and changes that finished with `noChanges` are not counted.

| Setting | Default | Meaning |
|---|---|---|
| `Capataz:Router:Enabled` | `true` | `false` turns the router off |
| `Capataz:Router:Provider` | `claude` | `claude`, `ollama` or `gemini` (HTTP `/models/{model}:generateContent`; neither counts as a Claude call) |
| `Capataz:Router:Fallback` | unset | Fallback provider when the primary router fails or is refused (`codex`, `dsh`, `ollama`, `gemini`, or `claude`) |
| `Capataz:Router:Advisor` | `shadow` | `off`, `shadow` or `on` (see "Rule advisor") |
| `Capataz:Router:Executable` | `claude` | The router CLI |
| `Capataz:Router:Model` | `haiku` | Passed as `--model` |
| `Capataz:Router:WorkerByRules` | `true` | The worker is chosen by rule; the model only classifies the request. `false` = the model also picks the worker |
| `Capataz:Router:ComplexOnly` | empty | Workers kept for complex tasks: never the automatic first choice; a fallback, escalation lead or repair only when the router called the task `complex`. A worker named by the request still runs |
| `Capataz:Router:TimeoutSeconds` | `30` | Time limit of the call; beyond it the local rules decide |
| `Capataz:Router:AvoidAtPercent` | `90` | A worker with this much of its quota used is not a candidate |
| `Capataz:Router:WarnAtPercent` | `75` | From this much used, the router is told to prefer another worker |
| `Capataz:Router:HistoryDays` | `30` | Days of history given to the router |
| `Capataz:Router:HistoryMinRuns` | `3` | Fewer runs than this are not shown to the router |

### No file changed

A change task whose worker exits with code 0, gives a non-empty answer and commits nothing **succeeds** with
`noChanges` and the warning `no files changed`: no repair and no escalation. When every subtask of a job ends this
way, the job skips integration and tests and ends `completed` with `noChanges` and the text in `answer`; it is not
`unverified` and can be continued like a question. The CLI shows the answer and exits 0. Without an answer, with a
non-zero exit code or at the step limit, the subtask fails as before and goes through the repair ladder.

### Pull and push

A request that asks only for git synchronisation ("faça pull e push", "git pull", "push na main", "sincroniza com o
remoto") is run by the server on the checked-out branch: no router, lead or worker, and no cost. It fetches; when both
sides have commits it merges in a temporary worktree; before a push it runs the job's test command (or the build
command) on the result; only then it fast-forwards your folder and pushes. A conflict or a failed command changes
nothing. It never forces a push, and it stops when the branch has no upstream, when a named `main`/`master` is not the
one checked out, or when `push` alone finds the remote ahead. If the push itself is rejected, the pull stays applied.
Anything more than that in the request takes the usual path. `Capataz:GitSync` (default `true`) turns it off. The job
is recorded as a question with `gitSync` set.

### Question mode

A **question** job answers on screen without changing anything (some are answered in the repository folder, see
"Direct answer"; what follows is the other path): no lead or plan, no build or tests, no integration
branch, no repair or escalation. One worker runs the request as a read-only task (DSH with
`--permission-mode read-only`, Codex with `--sandbox read-only`, Claude with only the `Read`, `Glob` and `Grep`
tools); whatever it leaves in its worktree is discarded. The router picks the worker among the allowed ones
(`allowedWorkers` in the API, `--workers` on `capataz run`, `workers` in `.capataz.json`); when the request says it is
a question and the router does not run, the first listed worker answers, or `dsh`.

**Shared worktree.** To avoid a new checkout per question, each repository has one reusable detached worktree in
`<DataDirectory>/qworktrees/{12 hex of the SHA-1 of the repo path}`. It is reset to the job's base commit
(`git checkout --force --detach` and `git clean -fdx`) when a question takes it, is recreated if that fails, and
gets no branch. It serves one task at a time: when it is busy or cannot be prepared (or
`Capataz:ReuseQuestionWorktree` is `false`), the question gets its own temporary worktree and branch, both removed
as before.

**Prompt.** The worker is told to read and search with its file tools (shell only for what they cannot do, such as
git history), to call independent tools in the same step and, when `Capataz:Lead:RepoMap` is on, to start from the
repository map sent in the prompt (the same map the lead receives, limited by `Capataz:Lead:RepoMapMaxChars`).

**Live progress.** While the worker runs, the Web UI subtask card and the CLI status line show its latest tool call
(`worker.activity`, see "Server-Sent Events"; DSH only), for example `passo 3 - lendo src/a.cs` in the CLI. It is not
stored, so a finished job does not replay it. The CLI status line needs a real console.

- **Web UI:** by default only the prompt is sent and the router decides. The composer has "auto" controls for mode
  (read or change) and plan, a worker selector (auto, `dsh`, `codex`, `claude`), and `/pergunta [text]`.
- **CLI:** `capataz run --question "<question>"` (not combinable with `--plan-only` or `--worker`) or `--change`, and
  `/pergunta [text]` or `/alterar [text]` in the interactive session. Without them the router decides, except that a
  prompt opening with a plain order to change ("crie o arquivo X", "fix the bug") is never run as a question.
- **API:** `POST /jobs` with `"question": true` or `false` (`testCommand` and `buildCommand` are ignored for a
  question; `planOnly` is rejected with `true`). Omitted, the router decides. The job state has `question` and
  `answer`; items of `GET /jobs` have `question`.

Uncommitted changes: a change sent from the web app that starts from the checkout takes them along
(`"includeUncommitted": true` in `POST /jobs`; on the CLI, `capataz run --include-uncommitted`). Merging such a job
commits only what the worker did and leaves your changes uncommitted; if the worker edited the same lines, the merge
is refused until you commit them. It is never merged automatically. A continuation of a delivery builds on that
delivery and does not take later uncommitted changes.

Limits: outside a direct answer a question only sees what is committed,
and it cannot run tests, builds or the project. A question that hits the step limit or otherwise fails is not retried;
`answer` keeps the last text the worker produced, if any. A completed question can be continued: a follow-up question
or change request receives the earlier conversation (see "Conversation context").

Screenshots: [`docs/ui/conversa-vazia.png`](docs/ui/conversa-vazia.png), [`docs/ui/conversa-fio.png`](docs/ui/conversa-fio.png).

**Budget** (`Capataz:Budget`, no limit by default): `MonthlyMoneyUsd` (workers and leads in `MoneyWorkers`, default
`dsh` and `copilot`; a paid lead adds to the spend but is never refused by it),
`ClaudeCallsPerDay`, `ClaudeCallsPerWeek` (router, lead and Claude worker calls), `WarnFraction` (0.8). At the money limit a paid worker is swapped for
the first allowed `SubscriptionWorkers` entry (`budget.blocked`, `swapped`) or refused (`budget_exceeded`). At a
Claude-call limit the lead and the rung 2 escalation are refused unless the job has `forceClaude`; the money limit
is never lifted by it. Warnings (`budget.warning`) are emitted once per kind and period.

**Fix.** A subtask that finishes without changing a file now triggers repair with `no_changes` instead of `build_failed`.

**Dependency install.** The verification worktree is a clean checkout without `node_modules`, so when the command
uses Node (`npm`, `npx`, `pnpm`, `yarn`, `node`) and does not install by itself, the backend first runs `npm ci`,
`pnpm install --frozen-lockfile` or `yarn install --frozen-lockfile`, dev dependencies included, in the root (or, without
a root lockfile, in each subfolder that has one). Nothing to configure. If the install fails, verification fails and the
tests do not run.

**Lockfile sync** (`Capataz:DependencySync`). Workers only edit, so a worker that adds a dependency cannot update the
lockfile. After a worker's (or repair's) commit, for each changed manifest that has the rule's lockfile next to it,
the backend runs the rule's command in that folder, commits the result (`capataz: sync lockfiles`) and only then
verifies. Each run is a `dependencies.synced` event; a failed sync does not stop the task (verification fails with
the real error and goes to repair). Defaults: `package.json` + `package-lock.json` →
`npm install --package-lock-only --ignore-scripts --no-audit --no-fund`; `package.json` + `pnpm-lock.yaml` →
`pnpm install --lockfile-only --ignore-scripts`. `Enabled` (true), `TimeoutSeconds` (300), `Rules` (list of
`{ Manifest, Lockfile, Command }`; configured rules replace the defaults).

**Acceptance (2026-11-24, [docs/M3-acceptance.md](docs/M3-acceptance.md)).** 241 tests pass (3 real-CLI tests
skipped without `CAPATAZ_REAL=1`). Real happy path: `Completed` in 51 s for US$ 0.239, peak RAM of the process
tree 710 MB.

**Budget guard with real workers (2026-12-10, issue #4).** Separate instance, `MonthlyMoneyUsd=0`,
`ClaudeCallsPerDay=0` (`Dsh:CheckBalance=false`, so the guard acts instead of the balance check). (1) `--workers dsh,codex
--skip-plan`: the subtask planned on `dsh` ran on `codex` (`route.reason = budget_swap`), approved, US$ 0.034. (2)
`--plan --workers codex`: the Claude lead was refused and the codex lead planned (`lead_fallback`), approved, US$ 0.12.
(3) `--workers dsh` only: failed in 0.9 s with `budget_exceeded: monthly money limit of 0 USD reached`, nothing spent.

## M6: worker catalog, routes, advisor and direct answer

### Workers (`Capataz:Workers`)

The catalog describes every worker: who can be chosen, how it is billed and what it can do. `dsh`, `codex` and
`claude` have built-in entries; `Capataz:Workers:<name>` overrides any field of them (what is left out keeps the
default) or declares a new worker. Before offering workers, Capataz leaves out those that are not registered, have no
executable, are at `Router:AvoidAtPercent` of their quota or are out of budget. Quota and budget never leave the
choice empty.

| Field of `Workers:<name>` | New worker | Meaning |
|---|---|---|
| `Enabled` | `true` | `false` disables the worker completely across catalog, routing, fallback, repair, critic, and tie-judge |
| `Description` | `another worker.` | Text about the worker given to the router |
| `Billing` | `Subscription` | `Money` or `Subscription`. For `dsh` and `codex` it does not override the default `Budget:MoneyWorkers` / `SubscriptionWorkers` lists |
| `Shell`, `Network` | `false` | Capabilities (informative) |
| `Models`, `Efforts` | empty | Values the router may choose |
| `CostRank` | `50` | Lower is cheaper (`dsh` 10, `codex` 20, `claude` 90) |
| `QuotaSource` | unset | Which quota reading applies (`claude`, `codex`) |
| `NeedsPlan` | `false` | Routed changes always get a plan, while `Router:PlanForCheapWorkers` is on (`dsh`: `true`) |
| `SimpleOnly` | `false` | A free or small model: first choice for simple tasks, last for the others (`opencode`: `true`; see "Simple tasks") |
| `Direct` | `false` | Never part of a plan (`claude`: `true`) |
| `CheapRepair` | `false` | Informative: the repair ladder does not read it yet (`dsh`, `codex`: `true`) |
| `AnswersInPlace` | `false` | May answer questions in the repository folder (`codex`: `true`; see "Direct answer") |
| `Command` | unset | `{ Executable, Args, PromptOnStdin, Model, Instructions, FailOnOutput }`: runs a CLI as a worker. With a built-in name it replaces that worker |

A `Command` worker runs `Executable` in the worktree. `Args` accept `{dir}`, `{model}`, `{effort}` and `{prompt}`; an
argument whose placeholder has no value is omitted (only that argument, so write `--model={model}`, not `--model` and
`{model}` as two items). `PromptOnStdin` (default `true`) sends the prompt on standard input. On Windows, `{prompt}`
with a `.cmd` or `.bat` executable is refused: use `PromptOnStdin`. `Model` fills `{model}` when the task asks for
none (repair attempts included); `Instructions` is placed before every prompt. `FailOnOutput` is a regular expression tried on each output
line: a match fails the run with the text of its `reason` group (or the match), whatever the exit code. The final message is the last 40 non-empty lines of
stdout. Tokens are read only from Antigravity's `stream-json` events (the `result` total, or the sum of the steps when
the run ends before it); cost is not read, and Capataz adds no sandbox of its own. A run that neither changes a file nor
answers fails with the last 5 lines of stderr in the reason.

GitHub Copilot CLI needs no `Command` worker: it is built in (see "GitHub Copilot worker" below). A `Command` worker
named `copilot` replaces the built-in one.

Google Antigravity is not run through a `Command` worker: wrapping `agy -p` in a third-party app is not supported on
consumer plans. Configure it with `Capataz:Antigravity:Profiles`, which runs `agy acp` (see "Antigravity profiles"
below).

### Routes

Lead, subtask, repair and direct-answer calls record the planned and the effective worker, model and effort, with a
reason (`request`, `router`, `rules`, `advisor`, `plan`, `budget_swap`, `quota`, `repair`, `lead_fallback`,
`escalation_model`). It travels in optional fields of existing events (`plan.requested`, `subtask.scheduled`,
`repair.started`), so older logs still load. The job state has `routes: [{ target, route }]` (`target`: `lead`,
`subtask:<id>`, `repair:<target>`, `answer`). `capataz status <id>` prints a `route:` line for each divergent one
(`<target>: <planned> → <effective> · <reason>`) and `capataz stats` a `routes:` line (calls, diverged, by reason).
The `Repair:MaxClaudeCalls` limit is counted from the job's log too, so it holds after a restart.

### Rule advisor (`Capataz:Router:Advisor`)

Fixed rules, with no model call, suggest an exit (`answer`, `direct`, `plan`) and a worker.

- `shadow`: the suggestion is saved with the job (`advice`) and changes nothing.
- `on`: it takes the router's place (no router call; the decision has `source: "advisor"`). It has no effect with
  `Router:Enabled` `false`.
- `hybrid` (default): decides high-confidence prompts locally and leaves the rest to the router.
- `off`: nothing is computed. Plan-only jobs get no advice in any mode.

`GET /stats/advisor?from=&to=` and `capataz stats --advisor [--from --to]` compare the advice with what was chosen:
`decisions`, `agreed`, `rate`, `claudeOverCheap`, `readyToEnable`, `byRule` and `divergences`. A choice fixed by the
request counts; a routed one counts only if its job completed; plan-only and escalated jobs never count. With the
router disabled, a job without a decision counts its default workers as the choice. The period is **the current month**
(UTC) by default: use `--from` to accumulate decisions across months. `readyToEnable` needs at least 20 decisions,
80% agreement and no `claude` suggestion where a cheaper worker was chosen. Nothing turns `on` by itself.

### Direct answer (`Capataz:DirectAnswer`)

Default `true`. A question whose routed worker has `AnswersInPlace` (by default only `codex`, run with
`--sandbox read-only`) is answered in the repository folder itself: no plan, worktree or branch, so it also sees
uncommitted changes. The answer comes in `job.completed` and in the job's `answer`; the run is recorded as the subtask
`answer` of the job. `decision.exit` is `answer`, `direct` or `plan`. The question takes the usual path (see "Question
mode") when the setting is `false`, the job has no routing decision, the worker does not answer in place or cannot run,
or `HEAD` is not the job's base commit (for example `--include-uncommitted` or a continuation of an integration branch).

Capataz compares `HEAD` and `git status` before and after; if they differ, the job fails with
`o repositório mudou durante a resposta` and nothing is reverted. The read-only sandbox was proven on Windows with one
real run (codex-cli 0.169.0, repository under `%TEMP%`: the write was denied). A `Command` worker marked
`AnswersInPlace` has no such sandbox, only the prompt and this check.

Limits:

- It runs outside the queue, so `MaxConcurrency` does not bound it.
- Cancelling the `answer` task does not stop the worker; cancel the job.
- A new write to a file that was already modified does not change `git status` and is not detected.
- Editing the repository while the answer runs makes the job fail.

### Advisor for workers

`capataz_ask_advisor` (MCP) / `POST /jobs/{id}/subtasks/{subtaskId}/advice` lets a worker that is stuck ask a strong model for advice in a single turn, without opening a new task.

- **What runs**: `claude -p` with `--model opus` on your Claude subscription (the same login the lead uses; API keys in the environment are stripped), in plan mode with `Edit`, `Write`, `NotebookEdit` and `Bash` disallowed, so it is read-only. It runs in the job's repository (a subtask's worktree is temporary), and its prompt carries the job request, the subtask title and the question. The answer comes back as text (`{ answer, model, tokens, costUsd, durationMs }` over HTTP).
- **Cap**: each call is run with `--max-budget-usd 0.5`. `Capataz:Advisor` has `Enabled` (`true`), `Model` (`opus`), `MaxBudgetUsd` (`0.5`; `null` or `0` = no cap), `MaxTurns` (`8`), `TimeoutSeconds` (`300`) and `Executable` (`claude`).
- **Budget**: every call goes through the Claude call budget (`Capataz:Budget:ClaudeCallsPerDay` / `ClaudeCallsPerWeek`) and counts as one Claude call. When the budget refuses, nothing runs: the endpoint answers `429` and the MCP tool returns an error (a `budget.blocked` event is written to the job). The job must exist, have the subtask and not be finished (`404` / `409` otherwise).
- **Record**: each call writes an `advisor.answered` event on the job, scoped to the subtask, with the question, the answer (or the error, for a call that ran but gave none), model, tokens, cost, duration and quota delta. Stats and the budget read it: `GET /stats` and `capataz stats` show it as the worker `advisor` and in `byRole.advisor`.
- **Inside a worker**: when `capataz mcp` was started by a process of the Capataz server (a worker whose CLI has it configured), it only offers the tools that read and `capataz_ask_advisor`, so a worker cannot create or merge jobs.
- **How a worker gets access**: Capataz does not hand its MCP server to the workers it starts, so a worker only has this tool if you configure `capataz mcp` (stdio) as an MCP server of that worker's own CLI (for example `claude mcp add capataz -- capataz mcp`, or the MCP settings of Codex). The worker also has to know its `jobId` and `subtaskId`, which the subtask prompt does not include yet. An external client that orchestrates jobs through `capataz mcp` can use it right away.

## Telemetry

Usage and cost come from the event log. The period defaults to the current month (UTC), and costs are estimates.

| Command | Endpoint | What it shows |
|---|---|---|
| `capataz stats [--from D] [--to D]` | `GET /stats?from=&to=` | Requests and approval; totals by role, worker and day; lead and routes |
| `capataz stats --advisor [--from D] [--to D]` | `GET /stats/advisor?from=&to=` | Advisor agreement (see "Rule advisor") |
| `capataz stats --trajectory [--from D] [--to D]` | `GET /stats/trajectory?from=&to=` | Trajectory rule in shadow mode over the history (all of it by default) |
| `capataz stats --quota-weights [--window 5h\|7d]` | `GET /stats/quota-weights?window=` | Token weights of the Claude quota by NNLS (see "Quota weights by token kind") |
| `capataz golden init\|run\|report` | `POST /golden/init`, `GET /golden`, `GET /golden/report` | Golden set (see "Golden set") |
| `capataz review <id> <verdict> [--note T]` | `POST /jobs/{id}/review` | Records a person's check of an approved job (`job.reviewed`) |
| `capataz budget` | `GET /budget` | Money for the month, subscription equivalent and Claude calls for the day and the week, with the limits |
| (Web UI sidebar) | `GET /usage` | Subscription quotas |

`D` is a `yyyy-MM-dd` date. A cancelled repair attempt also counts in the totals: it writes `repair.finished`
with `succeeded: false`, `reason: "cancelled"` and the partial tokens and cost known so far.

**Statistics screen.** The **Estatísticas** link (the UI label is in Portuguese) in the Web UI sidebar (or
`#/estatisticas`) opens the view for the chosen month (UTC): requests and approval, money and subscription equivalent,
calls and tokens, tables by role, worker and day, cache and calls without usage data, lead, routes and advisor. The
budget and quotas block always shows the current state, whatever the month.

**Cache and calls without usage.** Each `/stats` total carries `cachedInputTokens` (input read from the cache),
`cacheWriteInputTokens` (input written to the cache; Claude events also keep the split in `tokens.cacheWrite5mInputTokens`
and `tokens.cacheWrite1hInputTokens` when the CLI reports it) and `callsWithoutUsage` (calls that did not record tokens: they
count in `calls` but add zero tokens, so the totals may be underestimated). In `capataz stats` they appear as
`cache read X, write Y` and, when there are any, `N without usage data`.

**Codex cost** (`Capataz:CodexPrice`). The `codex` worker uses a subscription; Capataz estimates the cost of each run
that reports tokens and adds it to the subscription equivalent, not to money. The default, in USD per million tokens,
is `CachedInputPerMillion` 0.10, `InputPerMillion` 2 and `OutputPerMillion` 10, with no peak multiplier: the standard
API price of GPT-6.2 Sol, checked on the OpenAI pricing page on 2026-12-10 (cache writes, fast mode and long-context
rates are not modelled). Change it if Codex runs another model for you. The same price estimates the Codex lead and the
Codex critic.

**False green.** Nothing in Capataz can tell that an approved job was wrong, so a person checks a sample by hand and
records the verdict with `capataz review <id> correct|wrong|partial` (`POST /jobs/{id}/review` with
`{"verdict": "...", "note": "..."}`). Only a job that completed with its subtasks run can be reviewed (not a plan or a
question: 409). The latest review of a job replaces the earlier ones, `GET /jobs/{id}` shows it as `humanReview`, and
`/stats` gains `reviews` (`reviewed`, `correct`, `wrong`, `partial`, `falseGreenRate` = wrong / reviewed) for the
reviews made in the period; `capataz stats` prints it as `reviewed by hand`. Choosing the sample is up to you.

**OpenTelemetry traces (off by default).** Capataz emits spans for each job, each subtask run and each repair attempt
from the "Capataz" `ActivitySource`, built on the same data the events already carry. Nothing is exported, and no
exporter is registered, until you set an OTLP endpoint, for example a local Jaeger or Tempo:

```json
{
  "Capataz": {
    "Telemetry": {
      "Otlp": {
        "Endpoint": "http://localhost:4317",
        "Protocol": "grpc",
        "Headers": "x-api-key=...",
        "ServiceName": "capataz"
      }
    }
  }
}
```

Keys (all under `Capataz:Telemetry:Otlp`, so the environment variable form is `Capataz__Telemetry__Otlp__Endpoint`):
`Endpoint` (empty = off), `Protocol` (`grpc`, the default, or `http` for http/protobuf, where `/v1/traces` is appended
to the endpoint when missing), `Headers` (`name=value,name2=value2`, optional) and `ServiceName` (default `capataz`).
To try it with Jaeger: `docker run --rm -p 16686:16686 -p 4317:4317 jaegertracing/all-in-one`, set the endpoint to
`http://localhost:4317`, restart the server, run a job and open `http://localhost:16686`.

| Span | Per | Main tags |
|---|---|---|
| `capataz.job` | job | `capataz.job.id`, `capataz.job.question`, `capataz.job.plan_only`, `capataz.job.race`, `capataz.job.escalated`, `capataz.job.subtasks_completed`, `capataz.outcome` (`completed`, `failed`, `cancelled`), `capataz.failure_kind`, `capataz.reason` |
| `capataz.task` | subtask or task run (child of the job span) | `capataz.task.id`, `capataz.job.id`, `capataz.subtask.id`, `capataz.worker`, `capataz.model`, `capataz.effort`, `capataz.tokens.input`, `.cached_input`, `.output`, `.total`, `capataz.cost_usd`, `capataz.exit_code`, `capataz.timed_out`, `capataz.duration_ms`, `capataz.outcome` |
| `capataz.repair` | repair attempt (including the deterministic fix) | `capataz.job.id`, `capataz.subtask.id`, `capataz.repair.target`, `.rung`, `.attempt`, `capataz.worker`, `capataz.model`, tokens and cost as above, `capataz.outcome` (`succeeded`, `failed`), `capataz.reason` |

A failed job, task or repair attempt has span status `Error`. Costs are the same estimates as in the statistics.

**Server log.** Besides the console, the server writes to `<DataDirectory>/logs/server.log`, with the same level
filters as the host. Each line is `yyyy-MM-ddTHH:mm:ss.fffZ LEVEL Category: message`, followed by the exception, if
any. When it exceeds 5 MB the file becomes `server.log.1` (only one is kept). If the server started by the CLI does not
come up, look at that file.

**Budget example** in `<DataDirectory>/config.json` (on Windows, `%LOCALAPPDATA%\Capataz\config.json`), read when the
server starts. Without `Budget` there is no limit; the meaning of each limit is under **Budget**, above.

```json
{
  "Capataz": {
    "Budget": {
      "MonthlyMoneyUsd": 10,
      "ClaudeCallsPerDay": 40,
      "ClaudeCallsPerWeek": 150
    },
    "CodexPrice": {
      "CachedInputPerMillion": 0.10,
      "InputPerMillion": 2,
      "OutputPerMillion": 10
    }
  }
}
```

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

## Guard, repair and tool environment

- When the job verification or the repair ran with the TestGuard overlay (tests restored), Capataz verifies the final
  commit again without the overlay. If the branch fails its own tests, the job ends `needs_human`. If the repair
  reverted a production change the worker had made, the job also ends `needs_human`, naming the files.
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
- **Brief**: the plan schema has a required `decisions` array (decisions already made, passed to each subtask; plans without it still parse). The write prompt now states the closed list of files to edit, the verification command, the finish criterion, the time limit and a final report of up to 5 lines. The lead prompt adds effort rules (small request, 1 subtask; medium, 2 to 3; large, up to 6; never split sequential work).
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

What follows from it: do not give Capataz repositories or issues you do not trust while `dsh` (or an ACP agent with
a shell) is allowed; keep secrets out of the repository and the environment the server starts in; Capataz verifies
every change itself (build, tests, the test-tamper guard), so a worker cannot claim success it did not earn, but that
does not stop a shell from reading a file.

**`claude --bare` was evaluated and not adopted.** It would skip hooks, plugins, auto-memory and `CLAUDE.md`
discovery, but in bare mode Claude Code authenticates only with `ANTHROPIC_API_KEY` (or an `apiKeyHelper`) and never
reads the OAuth login. That would bill the API instead of the subscription, which is exactly what `ClaudeEnvironment`
prevents. `--strict-mcp-config` and `--disable-slash-commands` (with `Lead:StablePrefix`) already cut part of what bare
mode cuts.

## Duel mode and Bradley-Terry scores (`Capataz:Duel`)

Approved/rejected is a weak signal; a duel gives a pairwise one. With idle subscription quota (quota that would be lost at the reset: every window of the worker is under pace, the `UnderPace` signal also used by `Admission` and `Router:PreferIdleSubscription`), a share of the plain changes runs as a 2-way race between the worker chosen for the job and an idle-quota subscription worker of another model family. Quota costs nothing in that case, so the extra run is free. It reuses the race path (`RaceRoster.Plan`, `RaceArbiter`, `RaceJudge`) unchanged.

- **Off by default.** Options: `Enabled` (`false`), `Rate` (`0.1`, share of the eligible jobs), `MinDuels` (`20`), `PriorStrength` (`4`) and `Smoothing` (`1`). With `Enabled` off nothing changes: no extra signal read, no duel, no prior.
- **Eligible jobs**: a change that would run direct (no plan) on one worker chosen by Capataz. Never a job that names workers, a model, an effort or `--force-claude`, a continuation, a plan-only job, a question or a race.
- **Result**: after the arbiter picks the winner, `duel.recorded` (winner, loser, task kind `change`, the arbiter's reason and layer) is written to the job. A duel whose other contestant never ran (`no_changes`, `not_run`) or without a winner records nothing.
- **Scores**: `BradleyTerry.Fit` fits `P(i beats j) = s_i / (s_i + s_j)` by the MM algorithm (Hunter 2004) over all recorded duels, with `Smoothing` virtual games per worker (half won) against an average worker so that scores stay finite. Scores are scaled to a geometric mean of 1; `s / (s + 1)` is the chance of beating an average worker. See them with `capataz stats --duels` or `GET /stats/duels` (global and per task kind).
- **Bandit prior**: only while `Enabled` is on, with at least `MinDuels` duels and `PriorStrength > 0`, each arm gets the scores of its worker as pseudo-counts in the bandit's `global` scope: `PriorStrength` runs, `s/(s+1)` of them successes. The narrower scopes (kind, repository and kind) inherit it as their prior, and real runs outweigh it as they accumulate. Used by `Router:Advisor` `bandit` (and recorded in the trace of the other advising modes).

## Linux

Checked on 10/12/2026 on Ubuntu 26.04 (WSL2), .NET SDK 10.0.405, Node.js 26.15.0: `dotnet test tests/Capataz.Tests`
passes (2200 passed, 9 skipped, 0 failed), and a real job (`capataz run ... --change --skip-plan --workers codex --test
"python3 test_calc.py"`, codex CLI for Linux) ended approved with the integration verified (US$ 0.05, 14 s).

- Build: `dotnet publish src/Capataz.Server -c Release -r linux-x64` gives a single `capataz` binary (~106 MiB).
- Without the ICU library (minimal images, WSL Ubuntu without `libicu`) .NET stops at start-up; install `libicu` or set
  `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` (Capataz uses no culture-specific formatting). A console without a UTF-8
  locale also breaks the `dotnet` CLI: set `LANG=C.UTF-8`.
- The port comes from `Capataz:Port` (`Capataz__Port=5318`); `serve --urls` is ignored. The CLI finds the server through
  `CAPATAZ_URL`.
- The test suite needs `node` on `PATH`: the fake ACP agents, Copilot, the Codex app-server and the interrupt tests are
  Node scripts. Fake CLIs are `sh` scripts, made executable by the tests.
- Workers are the Linux builds of their CLIs (`npm i -g @openai/codex`, etc.), each with its own login. Under WSL a
  Windows login can be reused in place, without copying it, with a link: `ln -s /mnt/c/Users/<you>/.codex/auth.json
  ~/.codex/auth.json`.
- Under WSL, run Capataz and the repositories on the Linux file system (`~`), not on `/mnt/c`: worktrees and builds
  there are much slower, and Windows and Linux git would share one index.
- The desktop app is Windows-only; everything else (CLI, server, Web UI) is the same.
- Repository paths are compared case-insensitively on every OS (`ArmStatistics.RepoKey`), so on Linux two
  repositories whose paths differ only by case share history statistics.

## License

[MIT](LICENSE).

## Known limitations

- Paths handed to workers are resolved to their real location (`RealPath`, via `GetFinalPathNameByHandle`
  on Windows). This matters when the server runs inside an MSIX-packaged app (for example launched from the
  Claude desktop app): Windows silently redirects `%LOCALAPPDATA%` to the package's `LocalCache`, and
  Codex's sandbox refuses the redirected path (`CreateProcessWithLogonW failed: 267`). Junctions and
  symbolic links are resolved the same way. On Linux paths are only made absolute.
- The queue is in memory. `queued` tasks created through `/tasks` survive a restart (they are enqueued again from
  the event log), but a task that was running still becomes `task.failed` (`interrupted`). An interrupted job,
  including its queued subtasks, is not restarted automatically: resume it with `POST /jobs/{id}/resume`.
- "The worker only edits" is enforced by the prompt and by Capataz running the tests itself; Codex's
  `workspace-write` sandbox (used for changes) can still run commands.

## Orchestration, Routing & Connectivity Additions

- **Scoped quotas & circuit breaker (`Capataz:CircuitBreaker`, `Workers:<name>:QuotaScope`)**: Quota-scoped providers (Claude, Codex) report per-window/per-model usage, while `WorkerHealthTracker` temporarily excludes unhealthy workers after repeated timeouts/denials.
- **Hybrid routing, affinity & fallback (`Capataz:Router`)**: `Repair:CrossModelRung1` tries another cheap eligible worker in rung 1 when an attempt fails or is denied; `Router:Advisor = "hybrid"` decides high-confidence prompts locally; thread continuations pass `PreviousWorker` affinity; `Router:Fallback` delegates to `"codex"` or `"dsh"` when Claude routing is unavailable.
- **Loop guard, condensation & worktree hooks (`Capataz:StuckDetection`, `.capataz.json`)**: `StuckDetector` interrupts repeated tool/output loops (`stuck_loop`); `ConversationBuilder` condenses middle turns in 3+ turn threads while keeping root and latest turns; `.capataz.json` supports `copyFiles`, `setupCommand`, `beforeVerifyCommand`, and `setupTimeoutSeconds`.
- **Trajectory early escalation (`Capataz:Trajectory`)**: every worker run (subtask and repair) records its trajectory from the activity stream, stored as `trajectory` on `worker.finished`: tool calls, file changes, the call of the first change, the longest stretch of calls without a file change, the most repeated non-edit call, tool errors (failed commands, rejected tools; consecutive and identical), revert commands (`git checkout --`, `restore`, `reset --hard`, `stash`) and the longest time without a file change. The rule cuts a change run after `MaxCallsWithoutFileChange` tool calls (default `60`; `0` = off) without changing a file, from the start or from the last change; read-only runs are exempt. `MaxRepeatedCall` (the same non-edit call, tool and target, made N times in the run) and `MaxRepeatedError` (the same tool error seen N times) are off by default (`0`). With `EarlyEscalate` (default `false`) the run is cancelled when the rule fires, a `trajectory.escalated` event records the reason and the trajectory, and the task fails as `stuck_loop: no progress: ...`, so it goes to the same repair and escalation ladder as a loop; off, the rule runs in shadow mode and only its verdict (`rule`, `ruleAt`) is stored. `capataz stats --trajectory` (`GET /stats/trajectory`) replays the worker logs of the finished tasks through the rule and shows how often it would have fired on runs that failed (and the tool calls it would have saved) and on runs that succeeded, so it can be turned on with evidence. The default comes from this project's history (76 finished runs with tool calls, 12 failed): at 60 calls it fires on 3 of the 12 failures (all three ended at the step limit; the cut would have come 0, 12 and 44 calls before their end, 56 in all) and on 1 of the 64 successes (a run whose first edit came at call 77); at 50 it fires on 4 failures and 3 successes, at 40 on 5 and 9. Repeated calls (8 or more) and repeated errors (3 or more) never fired there, so they stay off. Small sample: check `stats --trajectory` on your own history before turning it on.
- **Copy-on-write directory cloning (`.capataz.json` `copyDirectories`)**: opt-in list of relative directories (for example `["node_modules", "bin", "obj"]`) carried from the main checkout into each new worktree instead of reinstalling or rebuilding. Default: empty, nothing changes. Each file is cloned without duplicating data when the filesystem allows it, and copied normally otherwise.
  - Windows: block clone (`FSCTL_DUPLICATE_EXTENTS_TO_FILE`) needs **ReFS**, for example a **Dev Drive**, with the repository and its worktrees on the **same volume**. On NTFS or across volumes Capataz copies normally.
  - Linux: reflink (`FICLONE`) on btrfs, XFS with reflink, and similar; falls back to a copy when the ioctl fails.
  - Symlinks and junctions inside those directories are skipped, never followed. The first clone failure turns cloning off for the rest of that directory, so the fallback costs one attempt.
  - Measuring: the `worktree.setup` event carries `directories` with one entry per directory (`directory`, `method` = `clone`/`copy`/`mixed`, `files`, `clonedFiles`, `bytes`, `durationMs`, `skippedLinks`) plus the total `durationMs`. Compare the same task with `copyDirectories` set on a Dev Drive versus on NTFS (`method` becomes `copy`), or against the previous `setupCommand` install time.
- **Base sync & auto-resume (`POST /jobs/{id}/sync-base`, `capataz sync`, `Capataz:AutoResumeInterrupted`)**: merges current `HEAD` into a completed job's integration branch, re-runs tests, repairs conflicts/failures automatically, and optionally resumes interrupted jobs at startup.
- **Cross-model diff critic (`Capataz:Critic`, `--review`, `/revisar`)**: runs an independent read-only review after integration verification and displays findings directly in the job panel. On by default (`Capataz:Critic:Enabled`, default `true` since 10/12/2026): a hand review of 15 approved jobs (`capataz review`, issue #21) found a false-green rate of 1/15 and 4/15 partial deliveries whose tests passed while a stated requirement was weakened or missing; the scout stays off, as nothing in that sample points to missing context.
- **Universal ACP workers, MCP server & webhooks (`Capataz:AcpWorkers`, `capataz mcp`, `Capataz:Notifiers`)**: connects external JSON-RPC 2.0 ACP agents, exposes Capataz job/diff/sync tools over stdio MCP, and emits asynchronous JSON/Discord/Slack webhooks on terminal job events.

### Antigravity profiles, app server, pools and defaults

- **`Capataz:Antigravity:Profiles`**: one worker per profile, with no `Command` to write. Each profile runs through the generic ACP worker (see `Capataz:AcpWorkers`) as `agy acp`: executable `Capataz:Antigravity:Executable` (`agy`), arguments `["acp"]`, model = the profile's `Model`, per-run timeout `Capataz:Antigravity:TimeoutSeconds`, pooled by default (`Capataz:Antigravity:Pooled`, default `true`, and `Capataz:Antigravity:IdleSeconds`, default `600`: one warm `agy acp` process per profile, one `session/new` per run; `false` starts a process per run). Each profile sets `Model`, `ModelFamily`, `QuotaScope`, `Description` and `CostRank`; the catalog properties (model family, quota scope, cost rank, `CheapRepair`, `AnswersInPlace`, `MaxContextTokens`, description) still apply to the routing of the profile.

  **Why ACP.** A Google employee stated that wrapping `agy -p` or `agy usage` in a third-party app is not supported on consumer plans and pointed to the ACP protocol (`agy acp`). So Capataz stopped doing both: the former `agy -p` worker and `Instructions`, `PermissionsJson`, `FailOnOutput` and `Effort` options (which only fit that path) are gone, and the permission handling is the ACP worker's (it confines the worker to its worktree). The `"antigravity"` lead and the `"antigravity"` router fallback were removed: `Capataz:Lead:Provider` or `Lead:Fallback` set to `"antigravity"` is an unknown provider, so the server falls back to the Claude lead (and ignores that fallback), and `Router:Fallback` accepts only `"codex"` or `"dsh"`; anything else makes the rules decide, with the reason `fallback '<name>' is not supported`. There is no Antigravity quota reading: its use does not count for pacing, exclusion or the admission queue, and only the circuit breaker (timeouts, denials) and cost rank steer work away from a profile.

  ```json
  {
    "Capataz": {
      "Antigravity": {
        "Profiles": {
          "agy-sonnet": { "Model": "claude-sonnet-5-5-low", "ModelFamily": "anthropic", "QuotaScope": "claude", "CostRank": 30 },
          "agy-gemini": { "Model": "gemini-3-pro", "ModelFamily": "google", "QuotaScope": "gemini", "CostRank": 40 }
        }
      }
    }
  }
  ```

- **`Capataz:CodexUseAppServer`** (default `false`, `Capataz:CodexAppServerIdleSeconds` `600`): Codex workers and the quota reading share one warm `codex app-server` process (one ephemeral thread per run) instead of spawning `codex exec` each time. It stays off: in the benchmark of issue #40 (6 small change tasks per arm, alternating order) it answered sooner (first output 0.4 s against 1.6 s median) but the whole run was not faster (median 56.9 s against 48.4 s for `codex exec`), since the model's turn dominates. Turn it on for `CodexAppServerReuseThreads` (a warm prompt cache across the runs of one job).
  - **`Capataz:CodexAppServerReuseThreads`** (default `true`, only with the app-server): consecutive Codex runs of the same job in the same worktree, sandbox and model continue one thread instead of starting a new one, so the provider's prompt cache stays warm. A thread is continued only after a turn that completed, never by two runs at once, and is forgotten when the job ends (at most 64 kept per process). Runs in another folder (each subtask and each repair has its own worktree) always start a fresh thread, as does every run without the app-server.
  - **Codex models**: the built-in `codex` entry offers `gpt-6-luna` (fast, the default of a ChatGPT account) and `gpt-5.6-terra` (balanced, for harder work) to the router; both were checked with `codex exec -m` on codex-cli 0.169. The chosen one is passed as `-m` to `codex exec` (and as `model` to the app-server). The names depend on the account and the CLI version: when yours differ, list them in `Capataz:Workers:codex:Models` (the names `codex` shows in its model picker or in `~/.codex/models_cache.json`, cheaper first), or set it to `[]` to leave the model to Codex's own `config.toml`. A name the account does not have fails the run ("model is not supported").
- **`Capataz:AcpWorkers:<name>:Pooled`** (default `false`, `IdleSeconds` `600`, `Model`): keeps the ACP agent process alive between runs, one `session/new` per run. Antigravity profiles are pooled by default (`Capataz:Antigravity:Pooled`): in the benchmark of issue #40 (5 small change tasks per arm) the pooled `agy acp` had a median run of 25.2 s against 32.1 s and a median time to first output of 4.9 s against 9.4 s, with no failures, and one process served all the runs. Other ACP agents were not measured, so they stay unpooled unless configured. `CloseGraceSeconds` (default `2`): how long an unpooled agent gets to exit after its input is closed before it is killed. In a read-only run (a question), every ACP worker now also rejects the agent's permission requests to edit, delete or move files.
- **GitHub Copilot worker (`copilot`)**: built in and opt-in: registered only when `Capataz:Copilot:Enabled` is `true` (default `false`) and `Capataz:Copilot:Executable` resolves on `PATH`. Each run starts `copilot --acp` and goes through the ACP worker (worktree confinement, permission answers, tool activity, the answer as it is written). It uses the Copilot CLI login (`copilot login`); a signed-out CLI refuses the session and the run fails as an auth problem. Catalog defaults: `Billing: Money` (Copilot bills per use in AI credits since Jun/2026; `copilot` is also in the default `Budget:MoneyWorkers`), `CostRank: 25`, `Shell: true`, `Network: true`, no `CheapRepair`, no `AnswersInPlace`, model family from `Capataz:Copilot:Model` (none for "auto"). Tokens are read from the ACP prompt answer when Copilot sends them; Copilot does not accept `--usage-output-file` with `--acp`, so AI credits and cost are not read. A turn that Copilot ends with `Error: Execution failed: ...` as its answer fails the run with that text: an unavailable model, `copilot login`/"not authenticated" are auth problems, the weekly rate limit and "100% used" (plan budget) are quota, other rate limits are rate limits.

  | Setting | Default | Meaning |
  |---|---|---|
  | `Capataz:Copilot:Enabled` | `false` | Off by default (opt-in): `true` registers the worker when the executable resolves. Set `Capataz:Copilot:Model` to a model your Copilot plan can use; with none available every run fails as an auth problem |
  | `Capataz:Copilot:Executable` | `copilot` | Resolved through `PATH`/`PATHEXT` |
  | `Capataz:Copilot:Model` | `null` | Passed as `--model` when the task asks for no model (the task's model wins); `null` = Copilot's own choice ("auto"). Copilot's ACP session lists only "auto", so the model always goes on the command line |
  | `Capataz:Copilot:TimeoutSeconds` | `600` | Per-run time limit (`0` = the task's) |
  | `Capataz:Copilot:MaxAiCredits` | `null` | Per-run cap passed as `--max-ai-credits` (Copilot's minimum is 30); a soft cap: Copilot ends the turn without tools once it is reached |
  | `Capataz:Copilot:Arguments` | `[]` | Extra arguments after `--acp` (e.g. `--disable-builtin-mcps`) |

  A task's effort is passed as `--reasoning-effort`; a read-only run adds `--deny-tool write`.
- **`Capataz:WarmPool`** (default `true`): verification runs in persistent slots (`verify-pool/<repo>/<slot>`), reset to the commit under test; dependencies are installed again only when a lockfile changed. `false` brings back one fresh worktree per verification.
- **`Capataz:DotnetSharedRestore`** and **`Capataz:DotnetSlotArtifacts`** (both default `false`): .NET verification tuning for large solutions.
  - Only a **recognized** command is touched: one or more `dotnet build` / `dotnet test` joined by `&&`, with at most one project/solution argument, only known options (`-c`, `-f`, `--filter`, `--logger`, `-o`, `-v`, `--no-build`, `--nologo`, `--blame*`, MSBuild switches such as `-v:m`, ...; anything after `--` is passed through) and no other shell syntax (pipes, redirects, `;`, `||`, variables, globs). Options that change what a restore produces or that already handle it (`-p`/`/p`/`--property`, `-r`/`--runtime`, `--os`, `--arch`, `--self-contained`, `--source`, `--configfile`, `--packages`, `--settings`, `--no-restore`, `--artifacts-path`, `@file.rsp`, `-restore`...) leave the command untouched. Any other command (npm, `make`, `cd x && dotnet test`, `dotnet run`...) always runs exactly as written.
  - `DotnetSharedRestore`: the recognized command first runs `dotnet restore [target]` (once per distinct target) and then every segment with `--no-restore`. In a `WarmPool` slot the restore is skipped while the restore inputs are the ones it ran from: a SHA-256 of the restore commands, every `*.csproj`/`*.fsproj`/`*.vbproj`/`*.proj`/`*.props`/`*.targets`/`*.sln`/`*.slnx`/`*.slnf`/`*.rsp`, `global.json`, `nuget.config` and `packages.lock.json` outside `bin`, `obj`, `node_modules` and dot-folders, and the SDK versions installed next to the `dotnet` on PATH (stamp in `.capataz-deps/dotnet-restore.sha256`). The packages themselves come from the NuGet global packages folder, already shared by every slot. A failed restore fails the verification as a dependency install failure.
  - `DotnetSlotArtifacts` (needs `WarmPool`): the recognized command (and its restore) gets `-p:ArtifactsPath=<slot>/.capataz-artifacts`, so build output lives in one per-slot folder that survives the reset. Tests that look for their files under `bin/<Configuration>/<tfm>` will not find them there.
  - Measured on this repository (two slots in parallel, `dotnet test tests/Capataz.Tests --filter ...`, peak working set of the process trees, on a machine kept at 100% CPU by other builds, so times are noisy): today, cold slots 83 s / 2.1 GB, warm slot with a new commit 33-84 s / ~1.1 GB, warm slot on the same commit 14-50 s / ~1.0 GB. With both options, interleaved pairs on the same commit went 27.9 → 21.2 s, 49.7 → 40.2 s and 46.4 → 33.9 s (the skipped no-op restore, about 7-12 s); with a new commit the pairs were mixed (49 → 28 s, 35 → 61 s, 84 → 75 s), as compilation dominates; peak memory did not change (~1.0-1.1 GB), and cold slots took 132 s / 0.9 GB in one noisy run. The artifacts folder gives no measurable gain over the `obj`/`bin` a slot already keeps (it only gathers the outputs of a slot in one folder). Hence both stay off by default.
- **Defaults turned on**: `Router:Advisor = "hybrid"`, `Repair:CleanCrossFamilyReset = true`, `WarmPool = true`, `FastGate = true`, `PrewarmOnPlan = true`, `Memory:Enabled = true` and `Mergiraf = "auto"`. Set `"shadow"`, `false`, `false`, `false`, `false`, `false` and `null` to go back.
- **Documentation-only changes**: when every changed file is documentation (`.md`, `.markdown`, `.txt`, `.rst`, `.adoc`), a subtask skips a plain `dotnet build` or `dotnet test` and the job skips its `dotnet test`. A subtask command with anything chained to it still runs.
- **`Capataz:FastGate`** (default `true`): before the full verification, a task runs a narrowed test command as a fast gate (.NET: the tests whose full name contains the name of a changed file; vitest: the related ones); when no narrowing is possible, or when the narrowed command passes without its output showing that a test ran, the full command runs. `false` always runs the full command.
- **`Capataz:PrewarmOnPlan`** (default `true`, needs `WarmPool`): readies a verification slot at the base commit while the lead is still planning, so the first verification does not wait for the checkout. It never holds a slot when `MaxConcurrentVerifications` is 1.
- **`Capataz:Mergiraf`** (default `"auto"`): uses the `mergiraf` structural merge driver in the merges Capataz makes. `"auto"` looks for `mergiraf` on PATH (off when it is not there), any other value is the executable path, `null` or `""` turns it off. The repository's own `.gitattributes` is never written.
- **`Capataz:Memory`** (`Enabled` default `true`, `MaxItems` `5`, `TtlDays` `60`, `UseOllama` default `false`): after a job ends, what it taught (repairs and blocking critic findings) becomes at most two short repo memories, without an LLM ("evite: ..." and "confirmado: ..."), or synthesized via local Ollama when `UseOllama` and `Ollama:Enabled` are on (falling back to templates on error). The most relevant ones for the next prompt and files of the same repo go into the lead and subtask prompts and expire after `TtlDays`. `Enabled = false` stops both saving and using them.
- **`Capataz:Ollama`** (`Enabled` default `false`, `BaseUrl` `http://127.0.0.1:11434`, `Model` `qwen3:8b`, `KeepAlive` `5m`, `NumCtx` `16384`, `Think` `false`, `TimeoutSeconds` `30`): local HTTP integration for single-turn tasks (`Router:Provider`/`Fallback = "ollama"`, 4th family in `RaceTieJudge`, `DiffCritic` provider/fallback, and `Memory:UseOllama`).
- **`Capataz:Gemini`** (`Enabled` default `false`, `BaseUrl` `https://generativelanguage.googleapis.com/v1beta`, `ApiKeyVariable` `GEMINI_API_KEY`, `Model` `gemini-4-hydrogen`, `RouterModel` `gemini-3.8-flash`, `CriticModel` unset, `ResearchModel` `gemini-3.8-flash`, `TimeoutSeconds` `120`): native Google Gemini REST integration (key read strictly from the environment variable via `x-goog-api-key` header) supporting `Lead:Provider = "gemini"`, `Router:Provider`/`Fallback = "gemini"`, `Critic:Provider`/`FallbackProvider = "gemini"`, `RaceTieJudge`, and optional external pre-plan `Lead:WebResearch` with Google Search grounding. Run `pwsh scripts/benchmark-gemini.ps1` to compare models (`gemini-3.8-flash`, `gemini-4-hydrogen`, `gemini-4-neon`, `gemini-4-carbon`) before choosing `Model`.
- **`answer.delta`**: an ephemeral event (like `worker.output`) with the answer of a question or direct answer as it is written: `{ "text": "...", "reset": false }`; `reset: true` discards the draft shown so far (a new attempt). The CLI conversation prints it live and does not repeat the answer in the job footer; the Web UI shows it in the job while it is generated.
- **`Capataz:Lead:StablePrefix`** (default `true`): the lead prompt keeps its fixed part (rules, schema, repo map) first and the request-specific part last, so the provider's prompt cache is reused across jobs. `false` brings back the previous order.
- **Antigravity profile overrides** (the profile still runs as `agy acp`): each profile in `Capataz:Antigravity:Profiles` can set `Enabled` (`false` disables the profile; also supported on `Capataz:AcpWorkers:<name>`), `CheapRepair` (the profile may take cheap repair attempts), `AnswersInPlace` (it may answer questions in the repository) and `MaxContextTokens`; unset (`null`) keeps the catalog default for that model.
- **Process slots**: repairs, direct answers and the diff critic run their processes under the same limit as the task runner (`MaxConcurrency` after `AutoConcurrency`, recalculated every `ConcurrencyRecheckSeconds`).
- **HTTP**: `POST /jobs` answers `202` at once with `status: "preparing"` (the preparation, routing included, goes on in the background); `POST /jobs/{id}/sync-base` answers `202 {"status":"started"}` and the result arrives as `job.synced` (`?wait=true` keeps the old synchronous answer); `POST /jobs/{id}/execute` accepts `{ "workers": { "<subtaskId>": "<worker>" } }`; `GET /jobs` is served from an in-memory cache.
- **MCP tools** (`capataz mcp`): `capataz_wait_job`, `capataz_cancel_job`, `capataz_resume_job`, `capataz_discard_job` and `capataz_execute_plan` (with `workers`); `capataz_create_job` also takes `continuesFrom`, `race`, `reproTest`, `model`, `effort` and `forceClaude`. Calls run concurrently, so `ping` answers while a slow tool runs.
- **Advisor (`capataz_ask_advisor`)**: see [Advisor for workers](#advisor-for-workers). MCP tool with `jobId`, `subtaskId` and `question`; it returns the advice text. HTTP: `POST /jobs/{id}/subtasks/{subtaskId}/advice` with `{ "question": "..." }`.
- **Decision data**: `worker.started` carries the `model` and `effort` the run really uses (the task's, else the worker's own default), and the worker history reads them. Each new subscription usage reading the router consumes is written once as a `quota.read` event in the stream `quota` (`source`, `windows` with `kind`, `scope`, `usedPercent`, `resetsAt`, and `fetchedAt`); nothing asks for extra readings. A bandit arm `worker:model` with no run of its own reads the runs of its worker whose model was not recorded. The effort is not part of the arm: the bandit's trace lists, in `efforts`, each effort the eligible workers have runs with for this kind of task (age-weighted `runs` and `succeeded`, and `mean`, the success rate shrunk to the arm's own), only as a record; it chooses nothing. Runs in a repository under the system's temporary folder count only for that repository. When `Router:WarnAtPercent` is not below `Router:AvoidAtPercent`, the warn level used is 15 points below the avoid level.
- **Lead trial (`Capataz:Router:PlanTrialRate`, default `0`)**: the share (0 to 1) of the changes that `PlanForCheapWorkers` would send to the lead that run directly instead, drawn at random. The draw is recorded in the job's `decision.planTrial` (`arm`: `lead` or `direct`, and its `propensity`); a request that fixes `skipPlan` is never drawn, and a direct job that fails still gets its planned retry. `capataz stats --advisor` and `GET /stats/advisor` show, per arm, the jobs that ended, the success rate with its Wilson interval, the mean cost (worker runs, repairs and lead calls), the median time and how many were retried through the lead; a direct job and its retry count as one. The same arms are also split by the plan-skip signals (`direct+signals` / `direct-signals`, `lead+signals` / `lead-signals`; `+` = short prompt, known project and no new dependency all fired) over the drawn jobs that recorded them.
- **Explorer before the lead (`Capataz:Lead:Explorer`, default unset)**: in a planned job, a read-only run of that worker (e.g. `codex`, on its subscription) in the lead's checkout lists the relevant files, entry points, test commands and risks, and the lead gets them as an "Explorer handoff" section after its stable prompt prefix (so the cached prefix does not change). It reuses the scout: it fails closed (no handoff when it fails, answers no JSON or changes the checkout), is recorded as `scout.finished` with subtask `explorer` and its cost enters `costByRole.scout`. A reused plan skips it. For the A/B, `Lead:ExplorerTrialRate` draws per planned job whether it runs, recorded in the job's `explorerTrial` (`arm`: `explorer` or `none`, `propensity`, `worker`); `capataz stats --advisor` and `GET /stats/advisor` show, per arm, the planned jobs that ended with a lead call, the approval rate with its Wilson interval, the mean lead cost, turns and input tokens, and the mean explorer cost.
- **Quota by pace (`Capataz:Router:QuotaPacing`, default `true`)**: each subscription window is judged by its pace, not by its level alone, because quota left at the reset is lost. The warn and avoid levels rise linearly with the share of the window already gone, from the configured ones at its start up to `PaceCeilingPercent` (default `95`) at its reset; a worker's signal is the window that presses most for its pace, not the fullest one. A window with no known reset or length gets no slack. `Capataz:Router:PreferIdleSubscription` (default `false`) makes the rule advisor put a subscription worker whose windows are all more than 10 points under their pace ahead of the pay-per-use workers.
- **Deferrable jobs (`deferrable: true` in `POST /jobs` and in the MCP tool, `capataz run --defer`)**: the job is accepted and waits, without running anything, until no other job is preparing or running and a subscription it may use is under the pace of every one of its windows (quota that would be lost at the reset; needs `Router:QuotaPacing`). One deferred job is let in at a time, so an interactive job never runs beside one that was let in after it started. The wait writes `job.deferred` and `job.admitted` (with the reason and the seconds waited); the job shows `deferred: true` while it waits, can be cancelled, and goes back to the wait after a server restart. `Capataz:Admission:PollSeconds` (default `120`) is the interval between looks; after `Capataz:Admission:MaxWaitHours` (default `24`, `0` = never) the job runs as soon as nothing else is running, with or without idle quota, except while every worker the request names is at or above the warn level for its pace (`quota_near_limit`): the longest wait never spends a subscription that is nearly gone. `capataz run --defer` returns at once instead of following the job.
- **Paired sets (`capataz paired`)**: the same tasks run once in every arm, to compare workers, models, efforts and lead against direct on equal ground. A set is a JSON file: `name`, `arms` (`name`, `worker`, optional `model` and `effort`, `skipPlan`, default `true`; `false` = through the lead) and `tasks` (`id`, `repo`, `baseRef`, `prompt`, `testCommand`, `buildCommand`). `capataz paired init <file>` writes one from the past: every tested change that was a request of its own, once per repository and prompt, on the commit it was made on, with one direct arm per worker. `capataz paired run <file>` creates one job per task and arm, marked `paired` and deferrable (they run one at a time, on idle quota; an arm whose worker has no subscription window only waits for the other jobs); `--now` runs them at once and `--again` repeats the pairs that already have a job. A paired job is never merged on its own, is not retried through the lead and is left out of the advisor report; its branches stay until discarded. `capataz paired report <set|file>` and `GET /paired/{set}` show each arm (success with its Wilson interval, mean cost, median time), the paired differences between arms with bootstrap 95% intervals over the tasks, and the gap between the best single arm and the oracle (a task solved by any arm) over the tasks that ended in every arm.
- **A worker without credit stays out**: an empty balance (for example DeepSeek's 402) opens the worker's circuit for `Capataz:CircuitBreaker:OutOfCreditCooldownSeconds` (default 6 hours), doubling each time a probe finds the account still empty, up to four times that; the opening survives a restart. Meanwhile the router, the advisor, the bandit and the in-job fallback leave it out and use the other workers. A deferrable job that names only workers that are out keeps waiting (`worker_unavailable`) instead of running to fail, `capataz paired init` offers no arm for them, and a paired run that ended without credit, cancelled or interrupted counts in no rate and is run again by `capataz paired run`.
- **Golden set (`capataz golden`)**: a fixed set of real tasks with an acceptance criterion each, run now and then to catch a quality regression after a change of model, prompt or routing. The set is `golden.json` in the data directory: `tasks` with `id`, `repo`, `baseRef` (the commit), `prompt`, `testCommand`, optional `buildCommand`, `checkCommand` (a second command that must also pass on the result; the job runs `testCommand && checkCommand` as its test command), `workers` (pins the allowed workers; empty = the router decides, as it would today), `sourceJob` and `acceptance` (free text). `capataz golden init [--from-history N]` (`POST /golden/init?limit=N`) proposes up to N candidates (default 50) from the history: changes that ended approved and were not reviewed as wrong, with a test command and their base commit, a request of their own (no question, plan, race, duel, continuation or paired run), in a repository that still exists, once per repository and request; those reviewed as correct come first, then the merged ones, each newest first. It does not replace an existing file without `--force`. **Curating is for you**: keep 30 to 50 varied tasks, drop the trivial ones, and tighten each criterion with `checkCommand`. `capataz golden run` creates one job per task on its base commit, deferrable (they run one at a time, on idle quota; `--now` runs them at once), tagged as a paired run of the set `golden-<UTC time>` with arm `golden`, so they are never merged, never escalated and stay out of the advisor report; it refuses while the last run still has jobs going (`--force` to start anyway). `capataz golden report` (`GET /golden/report`) compares the last run with the previous one over the tasks that ended in both (voided jobs, see paired sets, count in neither), lists the tasks that changed (regressed, fixed, new, missing, pending) and, when approval fell by more than `Golden:AlertDropPoints` points, prints a warning and exits 1.
- **Quota weights by token kind (`capataz stats --quota-weights [--window 5h|7d]`)**: every Claude call records how far the 5 h and 7 d windows moved (`quota` on `worker.finished`, `repair.finished`, each lead attempt of `plan.created` and `advisor.answered`; the fit reads all four, since Claude rarely runs as a worker when the router keeps it for planning and escalation). The command (`GET /stats/quota-weights?window=5h`) fits `Δutilization ≈ w_out·output + w_cw·cacheWrite + w_cr·cacheRead + w_in·input` by non-negative least squares (Lawson-Hanson active set, no intercept; input is the fresh input, without the cache) over the calls that ran alone (`concurrent == 0`), with a reading before and after no further apart than the window and no reset in between. It shows the weights in points of the window per million tokens, their ratio to output, n and R² (around the mean), and refuses with a message below `Budget:QuotaWeightsMinSamples` samples. Use from interactive sessions of the same account (the TUI) between the readings is unseen and shows up as noise. With `Budget:QuotaWeights` = `fitted` (default `off`), each Claude subtask holds, besides its cost estimate, the points of each window its worker's mean tokens of the last 30 days are expected to use (fits cached 10 minutes); the budget guard adds the points held by runs in flight and this run's estimate to the window it checks against `SubscriptionWindowThreshold`, and the router's paced quota (the 5 h "session" and 7 d "week" windows) adds the points held. Without a fit (too few samples) nothing is held.
- **Repair ladder by cost per working repair (`Capataz:Repair:ByCostPerSuccess`, default `true`)**: the repair attempts are decided from the repairs of the last `Repair:HistoryDays` days (default 30), by worker and trigger (`build_failed`, `test_failed`, `no_changes`, `max_steps`, `merge_conflict`, `critic_feedback`). A worker with at least `Repair:MinRunsToJudge` repairs (default 4) after the trigger at hand whose success is under one half even at the top of its Wilson interval is not tried again: on rung 1 another worker takes the attempt (or the rung is skipped), and on rung 2 the escalation is skipped without spending a Claude call. The cross-model worker of rung 1 is the one with the lowest expected cost per working repair (cost of an attempt over its chance of working; a worker that reports no cost uses its `CostRank` as cents), another family still first. `Repair:HandCostUsd` (default `0`, off) is what solving the failure by hand is worth: an attempt whose expected cost per working repair is above it is not made. Repairs that ended without credit or cancelled do not count, and because the history is a window, a worker left out is tried again in time. `capataz stats --repairs` and `GET /stats/repairs` show the history. Failures from quota, rate limit, provider auth/billing, transient infra, context overflow and stuck runs are dropped from this history. Older repairs weigh less (`Repair:HalfLifeDays`, default `7`), a repository with at least `MinRunsToJudge` repairs is judged on its own history before the global one, and a worker judged to fail is tried again after `Repair:RetestAfterDays` (default `3`). `GET /stats/repairs` lists only the global arms.
- **Expected value of rung 1 (`Capataz:Repair:HandCostUsd` > 0 with a repair history)**: before a cheap repair attempt, the policy weighs trying it against escalating at once. With V = `HandCostUsd` (what a fixed task is worth), P1 and C1 the chance and mean cost per attempt of the cheap worker after the trigger at hand, P2 and C2 those of the escalation worker (`claude`), from the repair history (pulled towards the worker's rate over every trigger and one half when there are few runs; a worker that reports no cost uses its `CostRank` as cents) and `Repair:DelayCostUsd` (default `0.02`) the cost of a wasted attempt: `Escalate = P2·V − C2` (0 when rung 2 is off) and `TryRung1 = P1·V − C1 + (1 − P1)·(Escalate − DelayCostUsd)`. When `Escalate` is the larger, another cheap worker worth trying takes the attempt (with `CrossModelRung1`), else rung 1 is skipped. The numbers are recorded in `repair.started` (`value`) of each rung-1 attempt, and in `escalation.started` (`value`) when they skipped rung 1. Without a history, or with `HandCostUsd` at `0` (the default), rung 1 is decided as before.
- **Race after a failed escalation (`Capataz:Repair:RaceAfterRung2`, default `false`)**: when the repairs of a subtask run out (rung 2 failed or was not made), the cheapest eligible worker of each of two model families (not the escalation worker, not Claude, both allowed by the budget) repairs it again, in parallel, each on a branch of its own (`<branch>-race-1`, `-race-2`) from the branch as it is; each attempt takes a process slot. Only work that passes the verification can win; with two, the race ranking decides (existing tests left alone, then fewer changed lines, then lower cost), the winner's commit becomes the tip of the subtask's branch and both race branches are deleted. It is recorded as `escalation.started` (`toRung` 3, `worker` `a+b`) and `repair.started`/`repair.finished` with `rung` 3 (route reason `repair_race`); its cost counts as repair, not escalation, and spends no Claude call. Not for integration repairs, and not with fewer than two families eligible. This is a narrow form of `--race` at the level of one subtask: it reuses `RaceRoster.Pick` and `RaceJudge.Rank`, not the job-level `RaceArbiter`.
- **Bandit kNN prior (`Capataz:Router:Bandit:KnnPrior`, default `false`)**: a contextual prior for the bandit from the past tasks most like this one. Each past run whose prompt is known (`task.created`) is embedded; for each arm (`worker:model`), the `KnnK` runs of that arm on the same kind of task (question or change) with the highest cosine to the new prompt, at least `KnnMinSimilarity`, add their similarity as Beta pseudo-successes or pseudo-failures to the arm's posterior in its narrowest scope (repository and kind). Their sum is scaled down to at most `KnnMaxWeight` runs per arm, so the prior is worth a few runs and the arm's own record outweighs it as it grows (the hierarchy's own prior weighs `PriorKappa`, `6`). A `worker:model` arm without neighbours of its own reads those of its worker without a recorded model, and a run in a throwaway repository counts only for that repository. The trace's `policyVersion` ends in `+knn` when the prior was used. **Embedding**: local and dependency-free (`HashedTextEmbedder`): hashed TF-IDF (2048 buckets, signed FNV-1a hashing) of words, word bigrams and character 3- to 5-grams, lower-cased and accent-folded, without Portuguese and English stop words, with the IDF fitted to the prompts being compared (so the boilerplate every subtask prompt shares counts little), L2-normalized. It was chosen over an ONNX sentence model to avoid a model download and a native runtime; a neural embedder can be plugged in by implementing `ITaskEmbedder` (e.g. Microsoft.ML.OnnxRuntime with all-MiniLM-L6-v2 or multilingual-e5-small: tokenize, mean-pool the last hidden state, L2-normalize) and registering it as the `ITaskEmbedder` singleton in place of the hashed one; the prior and its evaluation use only that interface. **Evaluation before turning it on**: `capataz stats --advisor` (and `knnPrior` in `GET /stats/advisor`) replays the bandit with and without the prior over the history, each decision rebuilt from the runs before it only (same decay and weights; no quota pressure, no duel prior): SNIPS, DR and ESS against the propensities the bandit recorded (decisions it applied to direct jobs that ended, as in the off-policy block), and a predictive replay over the period's labelled runs (Brier score and log-loss of the posterior mean of the arm that ran, overall and over the runs that had neighbours). With fewer than 200 labelled runs (the volume issue #23 waits for), or fewer than 200 logged decisions, the output says so.
- **Bandit cost pacing (`Capataz:Router:Bandit:Pacing`, default `false`)**: with a monthly money limit (`Budget:MonthlyMoneyUsd`), the bandit's cost weight λ (`Router:Bandit:LambdaPerUsd`, its starting value) is paced once a day: `λ ← max(LambdaMinPerUsd, λ + PacingEta · (spent − budget) / budget)`, budget being the monthly limit over the days of the month and spent what the paid workers cost that day (UTC). Days missed while the server was off are caught up (at most 62). λ is kept in `lambda.json` in the data directory; `GET /budget` (`banditLambdaPerUsd`) and `capataz budget` show it.
- **Deterministic before the model (`Capataz:Repair:DeterministicFix`, default `true`)**: when a build or test fails (`build_failed`, `test_failed`), the repository's fix command runs on the branch before any model is called, and the verification runs again. The command is `fixCommand` in `.capataz.json` (a formatter, a linter with autofix: `"fixCommand": "npm run lint:fix"`); without one, a .NET repository with one solution (or one project) at its root gets `dotnet format` over the C# files the work changed (`Repair:AutoDetectFix`, default `true`). What the command changed is kept only when the verification then passes; otherwise the branch goes back to where it was and the repair ladder starts as before. It is recorded as a repair of rung 0 by the worker `fix`, with no tokens and no cost, so `capataz stats --repairs` shows how often it saves a model call. `Repair:FixTimeoutSeconds` (default 300) limits the command. Besides that, the output of a failed verification now carries the lines that say what failed (compiler errors, failed tests, assertions, exceptions) even when they scrolled out of the last lines: up to 18 of them come first, between `[failures found earlier in the output]` and `[end of the output]`, followed by the tail, so the repair prompt gets the error and not only the summary.
- **Live quota signals on every job path**: job subtasks run as tasks, so `TaskOrchestrator` reads the `system/api_retry` and Codex rate-limit notices of their output while the process runs; the scout and the direct answer now do the same (`QuotaSignalParser.Report`), opening the quota circuit before the run ends.
- **Quota delta per Claude call**: `worker.finished` of a `claude` worker run carries `quota` = `{source, fiveHourBefore, fiveHourAfter, sevenDayBefore, sevenDayAfter, beforeAt, afterAt, concurrent}`: the utilization (fraction 0..1) known before the call and the last `rate_limit_event` of its own stream, with how many other Claude calls ran at the same time. It is absent when the stream had no reading. The data is meant for calibrating the quota cost of a call from its tokens; `beforeAt` tells how stale the before value is.
- **Router dsh fallback price**: the dsh fallback of the router costs its call with `Capataz:Dsh:Price` (passed by the server); without a price the cost is not estimated.
- **CLI rendering of every event**: `capataz` prints a line for every durable event type (`job.deferred`/`job.admitted` say why and how long, `race.started`, `escalation.started`, failed `repair.finished` with the reason, `budget.warning`, `job.repro`, dependency sync and test-guard events, the step limit and the 5-hour quota move on `worker.finished`); `quota.read` and the streamed output events are silent. A test fails when a new event type has no rendering decision.


### Provider order and new options

Candidates are ranked by `ProviderRanking`: non-direct workers first, then workers whose circuit is closed, then (with `Router:PreferIdleSubscription`) subscriptions with idle quota, then the effective cost, then subscription before money, then the name. The effective cost is `CostRank`, multiplied by the peak window for `dsh` only (`Dsh:Price`), plus a penalty of 40 for a worker that needs a plan unless `Lead:PlanSkipSignals` is on. Nobody is removed by the ranking; it only orders.

- `Capataz:Budget:MoneyWorkers` now defaults to `["dsh", "copilot", "gemini"]`.
- `Capataz:Antigravity:Profiles:<name>:QuotaSource` (default `"antigravity"`): the source that feeds the quota signals of the profile.
- `Capataz:CircuitBreaker:QuotaKnownResetMaxSeconds` (default `691200`): see the circuit breaker table.
- `Capataz:Repair:HalfLifeDays` (default `7`) and `Capataz:Repair:RetestAfterDays` (default `3`): see the repair ladder.
- `gemini` is registered only with `Capataz:Gemini:Enabled`, and is listed as unable to run when its API key variable is empty.
- With `Router:Provider` or `Critic:Provider` set to `gemini`, the router uses `Capataz:Gemini:RouterModel` (default `gemini-3.8-flash`) at thinking level `Capataz:Gemini:RouterEffort` (`low`), and the critic uses `Capataz:Gemini:CriticModel` (default: `Capataz:Gemini:Model`) at `Capataz:Gemini:CriticEffort` (`high`). An empty effort leaves the model's default.

## OpenRouter free / OpenCode

Free OpenRouter models can be used in two ways, both off by default: `openrouter` for single-turn calls (router, critic, repo memory) and `opencode`, a worker that runs the OpenCode CLI. The API key is read from the environment variable `OPENROUTER_API_KEY`; on Windows a server whose own environment lacks it reads the saved user variable at startup. The worker needs the v1 CLI (`npm install -g opencode-ai@1`): v2, which `scoop install opencode` now brings, dropped the flags it uses. Without the CLI the worker is switched off, with a warning in `server.log`. `capataz doctor` says whether the `opencode` executable and the key are present.

| Key | Default | Meaning |
| --- | --- | --- |
| `Capataz:OpenRouter:Enabled` | `false` | Turns on the single-turn client (also needs the key) |
| `Capataz:OpenRouter:BaseUrl` | `https://openrouter.ai/api/v1` | API address |
| `Capataz:OpenRouter:ApiKeyVariable` | `OPENROUTER_API_KEY` | Environment variable that holds the key |
| `Capataz:OpenRouter:Models` | `nvidia/nemotron-3-ultra-550b-a55b:free`, `google/gemma-4-31b-it:free`, `nvidia/nemotron-3.5-lightning:free`, `openrouter/free` | Models, tried in order |
| `Capataz:OpenRouter:RouterModel` | unset | Model the router tries first |
| `Capataz:OpenRouter:CriticModel` | unset | Model the critic tries first |
| `Capataz:OpenRouter:MaxRequestsPerMinute` | `20` | Requests per minute |
| `Capataz:OpenRouter:TimeoutSeconds` | `60` | Timeout of a call |
| `Capataz:OpenCode:Enabled` | `false` | Turns on the `opencode` worker |
| `Capataz:OpenCode:Executable` | `opencode` | CLI executable |
| `Capataz:OpenCode:Models` | `openrouter/nvidia/nemotron-3-ultra-550b-a55b:free`, `openrouter/google/gemma-4-31b-it:free`, `openrouter/openrouter/free` | Models, tried in order |
| `Capataz:OpenCode:TimeoutSeconds` | `900` | Timeout of a run |
| `Capataz:OpenCode:MaxContextTokens` | `128000` | Context limit of the worker |
| `Capataz:OpenCode:Arguments` | `[]` | Extra CLI arguments |

To use OpenRouter for single-turn work, set `Capataz:Router:Provider` to `openrouter`, `Capataz:Critic:Provider` to `openrouter`, or `Capataz:Memory:UseOpenRouter` to `true`.

**Limits**: free models allow 20 requests per minute and 50 requests per day, or 1000 per day on an account that has bought at least 10 credits. Free runs are recorded with cost 0.

**Failover**: when a model is rate limited (429) or unavailable, the next one in the list is tried. When all of them fail that way, OpenRouter is reported as exhausted.
