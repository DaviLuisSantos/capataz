# Remote access, API and events

Origin checks, remote access, HTTP API, Server-Sent Events and the event model, moved from the README.

### Requests from other sites

A page open in your browser can send requests to the local server, so every request other than GET, HEAD and OPTIONS is
checked for its origin, on loopback too, and answered `403` when it comes from another site:

- with `Sec-Fetch-Site`, only `same-origin` and `none` pass;
- without it, an `Origin` must have the same host and port as `Host` (`null` is refused);
- with neither header (CLI, MCP, scripts, `curl`) the request passes.

A reverse proxy in front of Capataz must therefore keep the original `Host`.

### Data backups

Both routes use the same origin and remote access checks as the other admin routes.

- `POST /backup` takes no body. It waits for the backup to finish and returns 200 with
  `file` (server path), `skipped`, `omittedSecrets` (paths only) and `requiresSecretReentry`.
  Re-enter omitted settings that are missing on the destination machine. A failed attempt
  returns 500. Check the last attempt with GET.
- `GET /backup` returns `backups` (regular ZIPs newest first, with `file` and `dateUtc`)
  and, when available, `lastAttempt` with `dateUtc`, `file` on success and `error` on failure.

Restore is local and offline. See [the steps](backup.md).

### Remote access

Off by default. To send tasks from another machine, set `Capataz:Remote:Listen` (for example in
`<data>/config.json`: `{"Capataz": {"Remote": {"Listen": "100.64.0.5:5317"}}}`) and restart the server. It keeps
listening on loopback and also listens on that address (`0.0.0.0:<Port>` or `[::]:<Port>` replaces the loopback
binding, which it covers).

- **Token.** Every request that does not come from loopback must carry the access token, a random 32-byte value
  (base64url) created on first use in `<data>/remote-token` (mode `0600` on Linux/macOS; on Windows the data
  directory is in the user profile). Without it, or with a wrong one, the answer is `401`. Loopback requests need no
  token. On the server machine, `capataz remote token` prints it and `capataz remote token --rotate` replaces it;
  the running server picks up the new token at once and the old one stops working. This main token has no expiry.
- **One token per device.** `capataz remote add <name> [--days <1-3650>]` creates another token, valid for 90 days unless
  told otherwise, and prints it once: only its SHA-256 is kept, in `<data>/remote-grants.json`. It opens the same things as the
  main one, and can be ended alone.
- **List and revoke.** `capataz remote list` shows the valid tokens and browser sessions; `capataz remote revoke <id>` ends
  one. Revoking a token ends the sessions opened with it. The Web UI does the same in Settings > Advanced > Integrations, only on
  the server machine (`GET /remote/access`, `DELETE /remote/access/{id}`; `403` from another one).
- **CLI and MCP.** On the other machine set `CAPATAZ_URL=http://<server>:5317` and `CAPATAZ_TOKEN=<token>`; both are
  sent with every request (`Authorization: Bearer <token>`), including `capataz mcp`. Any other client does the same.
- **Web UI.** Open `http://<server>:5317/?token=<token>` once: the server opens a session of that browser, answers
  with its cookie (`HttpOnly`, `SameSite=Strict`, `Secure` over HTTPS) and redirects to the same address without the token.
  The session lasts 30 days, or until the token expires if that comes first; the cookie holds a secret of its own, not the
  token. Live updates (SSE) use the cookie too. Rotating or revoking the token logs the browser out. Opening a session counts
  as a change in the limits below.
- **Limits.** Only for requests of other machines, per minute: 120 that change something by address and 240 by token, and 20
  with a wrong or missing token by address. Above that the answer is `429` with `Retry-After`. Reading and the event streams
  are not counted, so reconnecting several tabs is free, and the right token always passes the third limit.
- **Losing the access closes what is open.** An event stream is cut within 5 seconds of its token or session being replaced,
  revoked or expired.
- **Record of sensitive actions.** `<data>/audit.jsonl` gets one line, done or refused, for each merge, discard, pull request,
  local commit or push, deletion, configuration or key change, token creation, rotation or revocation, server stop and
  update: time, action, target, origin (`local`, `cli` or the address), the id of the token or session (the start of its
  SHA-256, as in `capataz remote list`), and the result. Never the token, a key or the text of a request. Calls over the limit
  leave one line per minute by address. `capataz remote log` prints the last 50, and the Web UI shows them below the accesses.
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

### Jobs

Fields of `POST /jobs` for a caller that already read the code (all optional):

- `files`, `contextFiles`, `decisions`, `acceptance`: go to the single worker; they need `skipPlan: true`.
- `plan`: `{ subtasks: [{ id, title, description, files?, dependsOn?, acceptance?, worker?, verifyAlone?, decisions?,
  contextFiles? }], summary?, atomic? }`, run instead of the lead's. The four fields above are refused with it (they go in
  the subtasks), and so are `planOnly`, `question`, `race` above 1, a chat and `skipPlan: false`.
- `includeUncommitted`: the worker also sees what is not committed (default `baseRef` only).
- `testsMayChange`: existing test files whose assertions the request changes on purpose (one path each, no pattern; not for a
  question or a chat). See [orchestration.md](orchestration.md#guard-repair-and-tool-environment).
- `swarm`: `off`, `auto` or `on`, how the plan of the lead is split, for this job; omitted, `Capataz:Swarm:Mode`. See
  "Split of the plan" in [jobs.md](jobs.md).
- `escalateOnFailure`: retry a failed job once with a lead; off by default with `plan`, and over MCP with `skipPlan: true`.
- `idempotencyKey` (1 to 128 characters): a name for this send. The same request with the same key and `origin.channel`, within 24
  hours, returns the job that already exists, with `duplicate: true`; another request with it is refused (`400`). The Web UI
  sends one with every message, so a lost answer does not create a second job.
- `versionOf`: the id of the first request of a conversation this one is another version of (redone, or with the question
  edited). It only puts both in the same conversation; nothing of that job reaches the new one. Not with `continuesFrom`: two
  jobs that continue the same job are already versions of each other.

Resume, execute, merge and discard run one at a time for each job. What happens when a connection drops or two devices use the same
session is in [remote-sessions.md](remote-sessions.md).

Every path in `files`, `contextFiles` and `testsMayChange` is relative and stays inside the repository. See
[orchestration.md](orchestration.md#plan-of-the-caller).

| Method | Path | Result |
|---|---|---|
| `GET` | `/jobs/search?q=&limit=` | The answers that have every word of `q` (3 letters or more), whatever the case and the accents: `[{ jobId, snippet, at }]`, newest first, one per job, `limit` up to 50 (20 when omitted) |
| `GET` | `/jobs/{id}/activity` | The tool calls of the job's workers |
| `POST` | `/jobs/{id}/subtasks/{subtaskId}/question` | Body `{ question, options? }`; waits and answers `200 { status: "answered" \| "timedOut" \| "noCaller", answer?, detail? }`; `400` empty or over 8000 characters, `404` unknown job or subtask, `409` finished or questions off |
| `POST` | `/jobs/{id}/questions/{questionId}/reply` | Body `{ answer }`; `200`, `400` empty or over 8000 characters, `409` no longer pending |
| `POST` | `/jobs/{id}/subtasks/{subtaskId}/retry` | Body `{ worker?, model?, effort?, fromScratch? }`: stops the running attempt and runs the subtask again; `202 { ok: true }`, `400` requested worker unknown or unable to run (disabled, no executable, no balance; nothing is written), `404` unknown job or subtask, `409` subtask not running or in repair, job finished or a race job |

The job state has `pendingQuestions` and `waitingInput`; the job list has `waitingInput`. A job of any origin may receive
a question, except a deferrable job and a round of a paired set. Job events:
`worker.question.asked` (`questionId, subtaskId, question, options?, expiresAt?`), `worker.question.answered`
(`questionId, subtaskId, answer?, timedOut`), `subtask.retry.requested` (`subtaskId, worker?, model?, effort?,
fromScratch`) and `tests.updated` (`commit, files, warning`).

A retry commits the partial work first (unless `fromScratch`); the change of worker does not count against the job's
tries and the job does not fail. The stopped attempt is logged as `task.failed` with reason `retry requested`, before the
new `subtask.scheduled`; if it succeeds at the moment of the request, its result stands and nothing is run again.

`model` without `worker` keeps the current worker (a model belongs to a worker); only `effort`, or an empty body, goes to
the next worker of the policy. If the policy refuses the requested worker (budget), the subtask runs again on the current
one; with a quota used up in a job of automatic workers, the policy may put another.

A running worker that prints nothing for 90 seconds is marked silent: `worker.silent` (`since`) and then `worker.resumed`
go in the task's stream, and the subtask of `GET /jobs/{id}` has `silentSince` meanwhile. At
`Capataz:StuckDetection:MaxIdleSeconds` it is stopped ([config.md](config.md#stuck-workers-stuckdetection)).

A job that ended `completed` with blocking findings of the critic that nobody fixed has `unresolvedBlocking` above `0` in
`GET /jobs/{id}`: continue the job to fix them before merging.

`swarm`: whether the plan was split, and why; `null` when nobody had to decide. `amendments`: the changes of the plan
while the job ran, in order. Each subtask of `GET /jobs/{id}` also carries `addedBy` (why the plan gained it while the job
ran; `null` for one of the first plan), `addedFor` (the subtask whose end asked for it), `integrated` (its work was merged
with the others' while the job ran) and `blocked` (why the last thing it asked for was refused).

### Pause, release, pull request and golden evaluation

| Method | Path | Result |
|---|---|---|
| `POST` | `/jobs/{id}/pause` | `{ status }`: `202 requested`, `200 paused`, `404 notFound`, `409 notRunning` |
| `POST` | `/jobs/{id}/release` | Starts a job that waits for others (`waitFor`) without waiting any longer: `202` with the job, `404`, `409` when it waits for none or continues a job with no result yet |
| `POST` | `/jobs/{id}/pr` | Body `{ title?, body?, base?, draft? }`; `{ status, number?, url?, branch?, message? }`: `200 opened` or `updated`, `404 notFound`, `409 notFinished` or `noIntegration`, `502 failed` |
| `GET` | `/golden/eval?run=` | `{ run, baseline, score, baselineScore, dropPoints, regressed, tasks: [{ task, jobId, approved, toolCalls, repeatedCalls, repeatedErrors, costUsd, score }] }` |

`POST /jobs` takes `waitFor` (ids of the jobs to wait for) and `waitUntil` (`completed`, `verified` or `merged`); while it waits, the
job, also in the list, has `waitsFor: { jobs, until }`. See [jobs.md](jobs.md), "Waiting for another job".

The job state has `paused` and `pullRequest` (the last `job.pr`). See [jobs.md](jobs.md#pull-requests-and-the-github-loop).

### Job timing

`GET /jobs/{id}/timing` returns `{ totalMs, phases: [{ phase, ms, count }] }` (`404` for an unknown job), measured
from the job's events: `prepare`, `plan`, `worktree`, `workers`, `merge`, `verify`, `repair`, `critic`, `visual`,
`text`, `repro` and `tail`. `worktree` adds up, per task, the time from its schedule to its worktree ready (the wait for a free worker included).
A phase that did not happen is left out; phases may overlap, so they do not add up to `totalMs`.
The CLI shows it with `capataz stats --timing <jobId>` (`--json` for the raw report).

### Artifacts

The files a job delivered.

| Method | Path | Result |
|---|---|---|
| `GET` | `/jobs/{id}/artifacts?all=` | `[{ id, name, role, mime, size, version, stage, subtaskId, meta }]`: the latest version of each name, or every version (newest first within a name) with `all=true`; `404` for an unknown job |
| `GET` | `/artifacts/{id}` | The content, with `Range` support; `404` for an unknown or removed artifact |

`GET /artifacts/{id}` always sends `X-Content-Type-Options: nosniff` and `Content-Security-Policy: sandbox`. PNG, JPEG,
WebP, MP4, WebM, PDF, WAV and MP3 are sent `inline`; every other type is an `attachment`. The file name goes in
`filename*=UTF-8''`.

### Pausing a workspace

| Method | Path | Result |
|---|---|---|
| `POST` | `/workspaces/{id}/pause` | Body `{ reason?, until?, running? }`, `running` being `finish` (the default) or `pause`. `200` + workspace with `pause: { at, reason?, until? }`; `400` for an `until` in the past or an unknown `running`, `404` unknown workspace. Pausing again replaces the reason and the date |
| `POST` | `/workspaces/{id}/resume` | `200` + workspace, also when it was not paused; `404` unknown workspace |

What a pause does: [jobs.md](jobs.md), "Pausing a project".

### Workspace files

Files attached to a workspace as context items, stored under `<data>/workspace-files/{workspaceId}/`.

| Method | Path | Result |
|---|---|---|
| `POST` | `/workspaces/{id}/files` | `201` + context item. JSON `{ fileName, content, pinned? }` for text files, or `multipart/form-data` with one file part named `file` and an optional `pinned` field. `400` validation problem, `404` unknown workspace |
| `GET` | `/workspaces/{id}/files/{itemId}` | `{ id, label, content, hash }` for notes and text files; `404` for binary files, missing items or unknown workspaces |
| `GET` | `/workspaces/{id}/files/{itemId}/raw` | The bytes of a binary attachment, with `Range` support; `404` for text files, missing items or unknown workspaces |
| `PUT` | `/workspaces/{id}/files/{itemId}` | Body `{ content, expectedHash }`; `200 { id, label, hash }`, `409` when the file changed, `404` for missing items |
| `DELETE` | `/workspaces/{id}/context/{itemId}` | `204`; deleting a file item also removes its file from disk |

A job of the workspace finds the binary files and the `.svg` in `.capataz/anexos/` of each worker's worktree, a folder git
ignores, and the lead and the workers are told their names. Most workers write only text, so a worker that uses one lists it
in `.capataz/anexos/copiar.txt` (`logo.png -> assets/logo.png`) and Capataz copies it into the project before the commit; a question or a chat answered by `claude` reads them where they are.

In a job of any kind but `code`, the `.md`, `.txt`, `.csv` and `.json` files are there too, as inputs to be read, for the workers, the
repairs and the lead. The text of one that fits in `Workspaces:MaxContextFileChars` and in what is left of `ContextMaxChars` still
goes whole in the prompt of the workers; a longer one is only named there, with its path, instead of entering in part.

Text extensions: `.md`, `.txt`, `.json`, `.yaml`, `.yml`, `.csv`, `.xml`, `.sql`, `.cs`, `.ts`, `.js`, `.py`, `.svg`.
Binary extensions: `.png`, `.jpg`, `.jpeg`, `.webp`, `.gif`, `.pdf`, `.wav`, `.mp3`, `.m4a`, `.ogg`, `.mp4`, `.webm`, `.ttf`, `.otf`, `.woff2`.
A binary upload must match the media type sniffed from its first bytes (for example, an `.mp4` whose brand is QuickTime is
refused), and a binary name in the JSON body is rejected as an unsupported text extension. In a multipart upload a text part is
read as UTF-8. Limits: `Capataz:Workspaces:MaxUploadedFileBytes` per text file and `MaxWorkspaceFilesBytes` per workspace;
`MaxUploadedBinaryBytes` per binary file (also the request body limit of the upload endpoint, plus a small margin for the
multipart envelope) and `MaxWorkspaceBinaryBytes` per workspace.

`GET /workspaces/{id}/files/{itemId}/raw` sends the same protective headers as `GET /artifacts/{id}`:
`X-Content-Type-Options: nosniff` and `Content-Security-Policy: sandbox`. PNG, JPEG, WebP, MP4, WebM, PDF, WAV and MP3 are
sent `inline`; every other type is an `attachment`, with the label in `filename*=UTF-8''`.

### MCP tools

`capataz mcp` offers the job lifecycle as tools. Besides one tool per operation:

| Tool | Arguments | Result |
|---|---|---|
| `capataz_create_batch` | `jobs`: 1 to 8 objects with the arguments of `capataz_create_job` | `{ jobs: [{ jobId, status, duplicate }] }`, in order; an invalid item is `{ error }` and the others are still created |
| `capataz_wait_all` | `jobIds`, `timeoutSeconds?`, `any?` | `{ jobs: [{ jobId, status, isTerminal, branch?, unverified, stat?, answer?, nextStep? }] }`; `any: true` returns when the first job ends; an unknown job is `{ jobId, error }` |
| `capataz_diff_job` | `jobId`, `stat?`, `files?` | The unified diff; `stat: true` gives only the lines added and removed per file (at most 2000 characters), `files` keeps only those files or folders |
| `capataz_wait_job` | `jobId`, `timeoutSeconds?`, `full?`, `includeStat?` | The job state; returns when it ends or asks for an approval or an answer; a finished job with a branch has `stat` (`includeStat: false` leaves it out) |
| `capataz_sync_base` | `jobId`, `timeoutSeconds?` (default 300, at most 3600) | The result of the sync |
| `capataz_job_activity` | `jobId`, `subtaskId?`, `sinceSeq?`, `limit?` (default 30, at most 200) | The latest tool calls, oldest first, and `lastSeq` for the next call |
| `capataz_job_artifacts` | `jobId`, `artifactId?`, `saveTo?` | The files of the job; a text of up to 32 KB; or the file written to the absolute path `saveTo`, never over an existing one |
| `capataz_reply_question` | `jobId`, `questionId`, `answer` | Answers a worker's question; only for a client outside the worker |
| `capataz_retry_subtask` | `jobId`, `subtaskId`, `worker?`, `model?`, `effort?`, `fromScratch?` | Runs a running subtask again, with another worker, model or effort; same rules and errors as the retry route above |
| `capataz_ask_caller` | `question`, `options?`, `jobId?`, `subtaskId?` | Only inside a worker: asks whoever created the job and waits for the answer |
| `capataz_check_compile` | `jobId?`, `subtaskId?` | Only inside a worker: compiles the projects of the files changed so far; runs no test (`POST /jobs/{id}/subtasks/{subtaskId}/compile`) |
| `capataz_open_pr` | `jobId`, `title?`, `body?`, `base?`, `draft?` | Pushes the branch of a finished job and publishes a pull request on GitHub; not available inside a worker |
| `capataz_local_git` | `repoPath`, `prompt`, `confirmation?` | Commit or push of the user's checkout: the first call only returns the preview and a `confirmation`, the second does it; not available inside a worker |
| `capataz_pause_job` | `jobId` | Pauses a running job; not available inside a worker |
| `capataz_release_job` | `jobId` | Starts a job that waits for others (`waitFor`) without waiting any longer; not available inside a worker |

Job answers carry `url` (the job in the Web UI), also each entry of `capataz_create_batch` and `capataz_wait_all`. The
answer about a single job lists in `artifacts` the latest version of each file it has so far (name, role, mime, size, id),
also while it runs; with `full: true` they come as part of the whole state.

`capataz_create_job` takes the fields of `POST /jobs` above. A call may be cancelled with `notifications/cancelled` (it
then gets no response). While `capataz_wait_job`, `capataz_wait_all` or `capataz_sync_base` waits, the server sends
`notifications/progress` when the call has a `progressToken` (every 15 s, and on milestones of the waited jobs), and
otherwise `notifications/message` on milestones only; `logging/setLevel` above `info` silences them.

`stat` and `files` are read by the MCP server from the diff of `GET /jobs/{id}/diff`; the HTTP API has no parameter for
them.

### Agent2Agent (A2A)

With `Capataz:A2A:Enabled` (off by default; a change takes effect after a restart) the server speaks A2A 1.0 over
HTTP+JSON, without streaming or push notifications: a job is a task. Off, all these routes answer `404`.

| Method | Path | Result |
|---|---|---|
| `GET` | `/.well-known/agent-card.json` (also `/.well-known/agent.json`) | The agent card; public also in remote mode |
| `POST` | `/a2a/message:send` | Creates a job from the text parts. `metadata.repoPath` is required; `metadata.testCommand` and `metadata.question` are optional; `message.taskId` continues that job, in the same repository when `metadata.repoPath` is missing. When that task is `INPUT_REQUIRED`, no job is created: the text answers its question (`metadata.questionId` when there is more than one), or `metadata.approvePlan: true` executes its plan. `metadata.planOnly: true` creates a job that waits for that approval |
| `GET` | `/a2a/tasks/{id}` | The task; a completed one has a `result` artifact with the summary or answer and the branch |
| `POST` | `/a2a/tasks/{id}:cancel` | Cancels it; `400 TASK_NOT_CANCELABLE` when it has ended |

States: `TASK_STATE_SUBMITTED`, `WORKING`, `INPUT_REQUIRED`, `COMPLETED`, `FAILED` and `CANCELED`. An `A2A-Version` header
other than `1.0` is refused.

### Warming a chat

`POST /chat/warmup` (same access rules as the other endpoints) asks the server to start the `claude` process of the next
first message of a new chat conversation, so that message does not wait for the CLI and its MCP servers to start. Body
(all optional): `{ workspaceId, repoPath, mcpServers, model, effort }` — what the first message will use; `mcpServers`
absent inherits the workspace's, `[]` means none. It answers `202` at once and never reports a failure. It creates no job,
writes no event and sends no prompt. At most one warmed process is kept per workspace; a repeated request with the same
settings starts nothing, and a process not used within 120 s is killed. The first message uses it only when it would have
started the same process; otherwise the warmed one is discarded. With servers that ask the user before a tool runs, the
warmed process holds an approval secret no job owns: a request made with it is refused until the first message adopts it.

### Connecting a provider

Used by the Providers page; accepted from this machine only. The key goes to the environment variables the provider
reads (in the server process and, on Windows, in the user's saved variables), never to a config file nor to a response,
and the server reports a pending restart.

| Method | Path | Result |
|---|---|---|
| `POST` | `/config/keys/{provider}` | `200 { variables, persisted }`. Body: `{ key }`. `provider` is `gemini`, `openrouter` (also written to `OPENROUTER_API_KEY`, which `opencode` reads), `dsh` or an `OpenAiCompatible` entry with an `ApiKeyVariable` (`groq`, `cerebras`, `nvidia`); `persisted` is false off Windows |
| `GET` | `/config/openrouter/connect?for=openrouter\|opencode` | Redirects to OpenRouter's OAuth (PKCE), with `http://localhost:<port>/config/openrouter/callback` as the return |
| `GET` | `/config/openrouter/callback?code=` | Exchanges the code for a key, saves it as above and redirects to `/?connected=<for>#/config/basico/provedores`, which switches the provider on and restarts |

### Repository memory

See [memory.md](memory.md). JSON is camelCase.

| Method | Path | Result |
|---|---|---|
| `GET` | `/memory?repoPath=&workspaceId=&status=&max=` | Memories of any status, expired ones included (`max` default 200) |
| `PUT` | `/memory/{id}` | Body `{ text?, reason?, kind? }`; the changed memory, or `404`. `400` for empty text, an unknown kind or a text or reason that looks like a secret |
| `POST` | `/memory/{id}/approve`, `/memory/{id}/reject` | The changed memory, or `404` |
| `DELETE` | `/memory/{id}` | `{ "deleted": true }`, or `404` |
| `POST` | `/memory/recall` | Body `{ repoPath, query, workspaceId?, sources?, max? }`; search results. `sources` is `memory` and/or `episode` (default both); `max` defaults to 3, at most 10 |
| `POST` | `/memory/eval/init?force=` | Writes the evaluation file; `409` when it exists and `force` is not `true` |
| `GET` | `/memory/eval/report` | Evaluation report, or `404` without the file |

`repoPath` may be a worktree: it is resolved to its main repository.

### Server-Sent Events

The stream replays the durable events after `Last-Event-ID` (header, or `?lastEventId=`), then follows
live and closes after the terminal event. Durable events carry `id: <seq>`; worker and test output is
streamed as non-durable `worker.output` / `verify.output` events **without** an id, so a reconnect
resumes from the last durable event. A `: keep-alive` comment is sent every 15 s.

The answer being written (`answer.delta`, no id either) is the exception: a connection to a job with one in progress starts with an
`answer.delta` of `reset: true` whose `text` is everything written until then, in place of what the client has.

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

## Usage and statistics

- `GET /claude/usage`: the Claude quota windows. `loginRequired: true` when the reading failed because Claude Code is
  not logged in.
- `GET /usage`: the usage entries of the Web UI sidebar. `loginCommand` is the command that logs in again
  (`claude auth login`, on the Claude entry), or `null` when no login is needed.
- `GET /fleet`: this installation, whether it receives data, those that sent it data (`installations`) and, when it sends,
  `sending` (`hub`, `lastSuccessAt`, `error`). `GET /stats?installation=` takes `all`, an id or a name; 404 when none or more than one has it.
- `POST /fleet/events`: what an installation sends to the central one, with `Authorization: Bearer <fleet token>`, from
  loopback too. That token opens nothing else. 404 unless `Fleet:Receive` is on. Answers with the last event it has.
- `GET /stats?from=&to=`: `byOutcome` is a list of `{ outcome, jobs, totals }` with the spend of the period by what
  became of its job: `used`, `answered`, `pending`, `discarded`, `failed`, `experiment` or `none`
  ([telemetry.md](telemetry.md)). `null` when nothing was spent.
  The optional `byActivity` list groups the same calls into `conversation`, `question`, `planning`, `code` and
  `unclassified`. Each entry has `{ activity, jobs, totals, averageLatencyMs, byModel }`. The `byModel` list contains
  `{ model, totals }` entries in descending call count order. A missing model is `unknown`. With no calls in the
  period, `byActivity` is null. Older servers may omit it.
  The optional `resilience` counts what the guards against stuck runs did: `sentBack` and `noChangesAvoided` (runs that
  changed nothing and were sent back, and those that then changed something), `loopNudges`, `shrinks` and
  `shrinksDelivered` (see [jobs.md](jobs.md)) and `streamStalls` (answers of free models cut because they went silent).
  `null` when there was nothing to count.
  The optional `delivery` says how the change jobs that ended in the period got there: `jobs`, `firstTry`, `helped`, `repairs`
  and `medianMinutes`. `checks` compares each number between the `reviewedRight` and the `reviewedWrong` jobs
  (`{ metric, right, wrong }`) and is `null` until there is one of each. See [metrics.md](metrics.md). `null` without such a
  job, and for other installations, which do not send all the events it needs.
- `GET /stats/free-calls?from=&to=&jobId=`: the free calls of the jobs, by default of the last 7 days. Each entry of `tasks` has
  the `role` of its calls: `plan` (the lead, its explorers and web research), `worker` (a subtask, or a direct answer), `repair`
  or `review` (the critics); `null` in the calls from before it was recorded and in those of no such step. `byRole` adds them up, as `byProvider` does, with
  those under `unknown`. What a worker fixes in its own run, before it delivers, counts as `worker`. `quarantined` lists the
  models that are out now because their provider does not have them (`provider, model, until, reason`), and
  `searchIndexRebuilds` when the search index of the database was rebuilt at startup in the period.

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
| `task.completed` | `approved` (tests passed or not), `verified`, `noChanges` and `doneOutside` (see "No file changed"), `partial` (see "Partial delivery") |
| `task.failed` | `reason` (timeout, no changes and no answer, `interrupted`, unexpected error) |
| `task.cancelled` | `reason` |
| `task.warm_repair` | `attempt, command, failureTail`: the check `command` failed and the same worker runs again in the same worktree |
| `worker.nudged` | `rule, text, delivered`: a worker without progress was told so, or one that changed nothing was sent back (`no_changes`) |
| `checkout.changed` | `worker, files, total, subtaskId?`: files of your checkout changed while the worker ran; `files` has at most 20 relative paths and `total` counts them all. A warning only ([jobs.md](jobs.md)) |

Derived status: `queued → running → verifying →` one of `approved` ("verified and approved"),
`rejected` (tests failed), `failed`, `cancelled`.

Lifecycle: create branch `capataz/{id}` (for a job's subtask, the internal ref of [jobs.md](jobs.md)) + worktree at the base commit → run the worker → commit
everything → if nothing changed, finish as described in "No file changed" → otherwise create a clean detached worktree at the commit, run the
test command there with a timeout, remove it → remove the task worktree (the branch is kept) →
terminal event. On timeout or cancel the whole process tree is killed; a job's subtask cancelled by request also loses
its branch (it holds no finished work), so a cancelled job leaves no worktree and nothing of an unfinished
subtask (branches of subtasks that already succeeded stay for `resume`; a standalone task keeps its branch). Tasks are queued in memory;
on startup a task created through `/tasks` that is still `queued` is enqueued again from the event log, so it
survives the restart. A task that was already running (or verifying), and any unfinished subtask of a job,
becomes `task.failed` with reason `interrupted`.

### Job events

| Event | Payload |
|---|---|
| `job.remote_behind` | `upstream, remoteCommit`: the checkout does not contain the remote commit. The job does not wait for this check, so the event may come at any point before the terminal one, or not at all |
| `text.started` | `provider, model?, commit`: a review of the text of a `general` job started ([jobs.md](jobs.md#text-critic)) |
| `text.finished` | `review?, skipped?, unverified, commit, cut?, partial, unread?, unused?`: it ended, or did not happen and `skipped` says why. `review` is `approved, summary, findings, provider, ...`, each finding with `severity, file, message, criterion?`; `cut` lists what was read only in part and `unread` the delivered files that were not text; `partial` says that this alone leaves the job unverified; `unused` has the cost of calls that gave no review. The last one is `textReview` of the job |
| `job.ready` | `reason` (`met`, `released` or `project_resumed`), `waitedSeconds`: a job that waited for others, or for its paused project, may start |
| `job.pause.requested` | `source`: a person asked to pause the job |
| `job.pr` | `number, url, branch, commit?, action` (`opened` or `updated`), `source` |
| `job.pr.round` | `number, round, cause` (`ci` or `review`), `keys, jobId?` |
| `hook.finished` | `hook` (`preVerify`, `postMerge`, `onFailure`), `command, exitCode, timedOut, durationMs, outputTail` |

### Memory events

| Event | Payload |
|---|---|
| `memory.injected` | `items` (`id, source, score, why, warning?`), `heldOut`, `target` (`prompt` or `repair`) |
| `memory.feedback` | `votes` (`id, useful`) |
| `memory.consolidated` | `added`, `rejected` (reasons of the entry gate) |
| `sessions.injected` | `jobIds` (the jobs of other sessions the prompt listed), `hash` (identifies the text) |

`memory.consolidated` and `memory.feedback` are written after the job's terminal event, so a client that stops
listening at the terminal event does not see them. See [memory.md](memory.md).

### Privacy event

| Event | Payload |
|---|---|
| `data.sent` | `provider`, `model?`: a provider is about to receive content of the job, once for each provider and model of a run |

`GET /jobs/{id}` has them all in `sentTo` (`[{ provider, model? }]`), with those of the preparation of the job. A job stopped
by the privacy level of its repository has `failureKind: "privacy"`. See [privacy.md](privacy.md#limiting-where-a-repository-may-go).
