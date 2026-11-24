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
