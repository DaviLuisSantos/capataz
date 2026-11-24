# Capataz

Capataz is a local orchestrator for coding agents. This is milestone **M1**, the backend skeleton:
a task comes in through the HTTP API, a worker (Codex) edits files in an isolated git worktree, the
backend verifies the result by running the tests in a **separate clean worktree**, and the diff is
returned. There is no lead agent, Web UI or CLI yet.

The worker only edits. The backend runs the tests, with a timeout, so a worker stuck in its own test
loop cannot hang the task.

## Run

Requirements: .NET 10 SDK, git, and the `codex` CLI on `PATH` (logged in).

```powershell
dotnet test
dotnet run --project src/Capataz.Server -c Release
```

The server listens on `http://127.0.0.1:5317` only (loopback, whatever `--urls` says).
Settings (`appsettings.json`, environment `Capataz__X`, or `--Capataz:X=...`):

| Setting | Default | Meaning |
|---|---|---|
| `Capataz:Port` | `5317` | Loopback port |
| `Capataz:MaxConcurrency` | `2` | Tasks running at once (each Codex run uses ~1 GB of RAM) |
| `Capataz:DataDirectory` | `%LOCALAPPDATA%\Capataz` / `~/.local/share/capataz` | Database, logs, worktrees |
| `Capataz:CodexExecutable` | `codex` | Resolved through `PATH`/`PATHEXT` (`codex.cmd` on Windows) |
| `Capataz:EnableFakeWorker` | `false` | Registers the in-process `fake` worker |

Data directory layout: `capataz.db` (event log), `logs/{taskId}.jsonl` (raw worker stdout),
`logs/{taskId}.stderr.log`, `worktrees/{taskId}` and `verify/{taskId}` (both removed when the task ends).

## API

Errors use `application/problem+json` (ProblemDetails; validation errors under `errors`).

| Method | Path | Result |
|---|---|---|
| `POST` | `/tasks` | `202` + derived state. Body: `{ repoPath, prompt, worker, testCommand, timeoutSeconds, baseRef? }` |
| `GET` | `/tasks/{id}` | Derived state |
| `GET` | `/tasks/{id}/events` | Server-Sent Events (see below) |
| `GET` | `/tasks/{id}/diff` | `text/x-diff` from the base commit to the task commit; `409` if nothing was committed |
| `POST` | `/tasks/{id}/cancel` | `202` (running: process tree killed), `200` (was queued), `409` (already finished) |

`repoPath` must be an absolute path inside a git work tree (it is normalised to the top level).
`baseRef` defaults to `HEAD`. `timeoutSeconds` (1–86400) applies to the worker and, separately,
to the test command. `worker` is `codex` (or `fake` when enabled).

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
| `task.created` | `repoPath, prompt, worker, testCommand, timeoutSeconds, baseRef, baseCommit` |
| `worktree.created` | `path, branch` (`capataz/{taskId}`), `baseCommit` |
| `worker.started` | `worker` |
| `worker.finished` | `exitCode, tokens, durationMs, timedOut, cancelled, finalMessage` |
| `changes.committed` | `commit, files` (`git add -A` + commit in the task worktree) |
| `verify.started` | `command, commit` |
| `verify.finished` | `passed, exitCode, timedOut, durationMs, outputTail` (last 40 lines) |
| `task.completed` | `approved` (tests passed or not) |
| `task.failed` | `reason` (timeout, no changes, `interrupted`, unexpected error) |
| `task.cancelled` | `reason` |

Derived status: `queued → running → verifying →` one of `approved` ("verified and approved"),
`rejected` (tests failed), `failed`, `cancelled`.

Lifecycle: create branch `capataz/{id}` + worktree at the base commit → run the worker → commit
everything → if nothing changed, `task.failed` → create a clean detached worktree at the commit, run the
test command there with a timeout, remove it → remove the task worktree (the branch is kept) →
terminal event. On timeout or cancel the whole process tree is killed. Tasks are queued in memory;
on startup any task without a terminal event becomes `task.failed` with reason `interrupted`.

## M2a: jobs (lead + subtasks)

A **job** is a request in plain language. A *lead* (the `claude` CLI, planning only, never editing) turns it
into a plan of **subtasks**; each subtask then runs as an ordinary task (worker edits in its own worktree,
Capataz verifies) on the same queue, so `MaxConcurrency` still bounds the whole server. Workers: `dsh`
(DeepSeek, priced per token) and `codex`. `/tasks` works exactly as in M1.

1. `plan.requested` / `plan.created`: the lead gets up to **two attempts**; the second one receives the error
   of the first (unreadable answer or validation errors). Two failures give `plan.rejected` + `job.failed`.
   The validator checks ids, dependencies, cycles and allowed workers, and **adds a dependency** between two
   subtasks that declare the same file (reported in `addedDependencies`).
2. `planOnly: true` stops there (`job.completed` with `planOnly`, job status `planned`).
3. Otherwise every subtask whose dependencies succeeded starts. Its branch is
   `capataz/job-{last 8 hex of the job id}/{subtaskId}` and, before the worker runs, the branches of all its
   direct and transitive dependencies are merged into its worktree (a conflict fails the subtask).
4. `buildCommand` (optional) is the verification of each subtask; without it a subtask is approved without
   verification (`task.completed` has `verified: false`). `testCommand` is required and recorded for the
   final check of the whole job (planned for M2b, not run yet).
5. A failed subtask marks its transitive dependents `subtask.skipped` ("dependency X failed"), lets the
   running ones finish and ends the job with `job.failed` ("subtask X failed: ...; completed: [...]").
   Nothing is merged into your branch: results stay in the `capataz/job-*` branches.

| Method | Path | Result |
|---|---|---|
| `POST` | `/jobs` | `202` + job state. Body: `{ repoPath, prompt, testCommand, buildCommand?, allowedWorkers?, baseRef?, planOnly? }`. `allowedWorkers` defaults to `["dsh","codex"]`; **list them from cheapest to most expensive**, the lead prefers the first |
| `GET` | `/jobs/{id}` | State, folded from the events (404 if unknown) |
| `GET` | `/jobs/{id}/events` | SSE of the whole job: its own events plus every subtask's task events and live worker output |
| `POST` | `/jobs/{id}/cancel` | `202` cancelling, `200` cancelled before start, `409` already finished, `404` unknown |

The job state has `status` (`planning`, `planned`, `running`, `completed`, `failed`, `cancelled`), `plan`,
`addedDependencies`, `planAttempts`, `subtasks[]` (`status`: `pending`, `queued`, `running`, `verifying`,
`succeeded`, `failed`, `skipped`, `cancelled`, plus `taskId`, `branch`, `commit`, `tokens`, `costUsd`,
`durationMs`, `reason`), `tokens` (lead + workers), `leadCostUsd`, `workerCostUsd`, `estimatedCostUsd`,
`durationMs`, `reason` and `completedSubtasks`.

**Events.** The job stream (id = job id) has `job.created`, `plan.requested`, `plan.created`, `plan.rejected`,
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
| `Capataz:Dsh:MaxSteps` | `40` | Step limit; the process tree is killed beyond it |
| `Capataz:Dsh:Price:*` | 0.003 / 0.15 / 0.60 | USD per million tokens: `CachedInputPerMillion`, `InputPerMillion`, `OutputPerMillion` |
| `Capataz:Dsh:Price:PeakMultiplier` | `2` | Applied inside `PeakWindowsUtc` (`["01:00-04:00","06:00-10:00"]`) on `PeakDays` (Mon-Fri), UTC |
| `Capataz:Lead:Executable` | `claude` | The planner CLI (uses your Claude login, not an API key) |
| `Capataz:Lead:Lean` | `false` | Adds `--safe-mode` (smaller context, cheaper) |
| `Capataz:Lead:Model` | unset | Passed as `--model` when set |
| `Capataz:Lead:TimeoutSeconds` | `300` | Time limit of one planning call |

**Limitations.** A job that is running when the server stops is marked `failed` (`interrupted`); there is no
resume. Subtasks are not merged back into the base branch and the job's `testCommand` is not executed yet.
Parallel subtasks must not touch the same files; the validator serializes them when the lead declares it,
but an undeclared overlap fails the dependent subtask with a merge conflict. Costs are estimates: the lead's
cost is what the CLI reports, a DSH cost comes from the configured price table.

**Acceptance (2026-11-24, details in [docs/M2a-acceptance.md](docs/M2a-acceptance.md)).** Real lead and real
DSH workers on the M0 test repo: planning only cost US$ 0.41 with the default lead and US$ 0.16 with
`Lead:Lean=true` (same quality, 27 s versus 29 s). A real job (lean lead, 2 parallel DSH subtasks, `dotnet build`
as verification) completed in 55 s for US$ 0.147 (lead 0.143, DSH 0.004), left two `capataz/job-*` branches and
peaked at 121.6 MB for the server and about 800 MB for the whole process tree (sampled). 101 tests pass.
Known gap: DSH's real `final` line carries `reason` as an object, which the parser does not read yet (no effect
on results).


## Layout

- `src/Capataz.Core` — domain: events and fold, workers (`IWorker`, `CodexWorker`, `FakeWorker`), process
  runner, git worktrees, verification, queue and orchestrator, EF Core event store. No ASP.NET dependency.
- `src/Capataz.Server` — ASP.NET Core Minimal API and hosted services.
- `tests/Capataz.Tests` — xUnit: fold, Codex JSONL parser (uses `%TEMP%\capataz-m0\wt-codex.jsonl` when
  present), process-tree kill, worktree manager, event store, full API flow with the fake worker.

## Known limitations

- Paths handed to workers are resolved to their real location (`RealPath`, via `GetFinalPathNameByHandle`
  on Windows). This matters when the server runs inside an MSIX-packaged app (for example launched from the
  Claude desktop app): Windows silently redirects `%LOCALAPPDATA%` to the package's `LocalCache`, and
  Codex's sandbox refuses the redirected path (`CreateProcessWithLogonW failed: 267`). Junctions and
  symbolic links are resolved the same way. On Linux paths are only made absolute.
- The queue is in memory: queued tasks are lost (and marked `interrupted`) on restart.
- "The worker only edits" is enforced by the prompt and by Capataz running the tests itself; Codex's
  `workspace-write` sandbox can still run commands.
