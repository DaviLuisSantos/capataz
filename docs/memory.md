# Repository memory

Capataz keeps two things about a repository, both in its local database (`capataz.db`):

- **Memories**: short lessons learned from jobs, with the files that back them.
- **Episodes**: a summary of each finished job (request, files changed, outcome, test result, repairs).

`Capataz:Memory:Enabled` (default `true`) turns the whole cycle on or off. A failure in any step of it is only logged
and never fails a job.

## Kinds and states

| Kind | What it is |
|---|---|
| `fact` | A verifiable fact about the code |
| `pitfall` | A trap: something that failed |
| `decision` | A decision or preference of whoever asked |

Each memory also has a polarity: negative (shown to agents as "evite", avoid) or positive ("confirmado", confirmed).

| Status | Meaning |
|---|---|
| `candidate` | Waiting for approval; never given to a job |
| `active` | Given to jobs while not expired |
| `superseded` | Replaced by a newer lesson that says the opposite |
| `rejected` | Out of use; kept in the database |

Memories expire after `Memory:TtlDays` (default 60). An expired one is no longer used, but it is not removed.

Memories stored before this version were turned into `rejected` with origin `legacy`. Nothing was deleted; each one can
be approved again.

## How a lesson enters

When a job completes or fails and it had repairs or blocking critic findings, Capataz extracts at most two lessons, one
negative and one positive. They are written by the first available provider of `Memory:Providers` (`openrouter`,
`ollama` or an OpenAI-compatible provider). With none, only the blocking critic findings are kept. A cancelled job
teaches nothing.

An entry gate refuses a lesson when:

| Reason | When |
|---|---|
| `operational` | It is about a failure of the operation (quota, network, timeout, no changes, step limit, cancellation), or about a worker: who fixed what, or how much quota it had left |
| `request_scope` | It repeats a restriction of that one request ("only the CLI", "do not touch X", "outside the scope") or says what that job left undone |
| `secret` | It looks like it contains a secret |
| `no_citation` | No file it cites exists in the job's commit |

A lesson enters as `active` only when all of these hold: it is a `fact` or a `pitfall`, a repair succeeded, the job has
a `testCommand` whose verification passed after that repair, and the job brought no outside text (cited issues, or a
`http://` / `https://` address in the request). Otherwise it enters as `candidate`.

A lesson that says nearly the same as a stored one of the same repository and project, about a shared file, does not
create a new row: the stored one gains the citations and lives longer, and keeps its status.

When a new `active` lesson contradicts an `active` one (opposite polarity, shared file, similar text), the old one
becomes `superseded`. A `candidate` does not supersede anything; it only does when it is approved.

Discarding a job rejects the memories learned from it and makes the ones they had superseded `active` again. Rejecting
a single memory by hand does not bring back what it had superseded.

## Citations

Each cited file is stored with the blob it had in the job's commit. When a memory is about to be given to a job, the
citations are checked against that job's base commit:

- a cited file is gone: the memory is left out;
- a cited file changed: the memory goes in with a warning to check it;
- all the same: it goes in as it is.

## Search

Only `active`, unexpired memories of the repository are searched. Scope follows the project: without a project, only
repository-wide memories; a project with `memoryMode` `inherit` sees those plus its own; `project_only` sees only its
own. Episodes follow the same scope.

The ranking combines the files the request cites and full-text search (words, plus parts of identifiers), inside the
local database. A result whose file the request cites comes first; without a cited file it needs two distinct terms or
one identifier. An unrelated request gets nothing.

## What a job receives

- **In the prompt** (lead, workers and direct answers; not chat): up to `Memory:MaxItems` memories (default 3) within
  `Memory:MaxChars` characters (default 2000), one line each, marked as data from earlier jobs and not as instructions.
- **In a repair**: the failures and fixes recorded by the most similar earlier job (its episode), when there is one.

Each inclusion is recorded as a `memory.injected` event with the reason of each item.

## Other sessions of the project

A job is also told what the other sessions are doing (`Capataz:Sessions`, see [config.md](config.md#other-sessions-of-the-project-sessions)).
The list comes from the job events, not from the memory: it calls no model and works with `Memory:Enabled` off.

- **What it lists**: up to 5 jobs changing the same repository now and up to 5 that finished in the last 72 hours, each on one
  line with its state, branch, request and files. The jobs of the same conversation are left out, since the prompt already
  carries them. All the worktrees of a repository count as the same one.
- **Who gets it**: the lead, the workers, questions and chat. With nobody else around, the prompt is the same as without it. A
  resumed conversation gets the list again only when it changed.
- **Scope**: the same as the memory. Without a project, only jobs without one; in a project, its jobs and the ones without a
  project; with `project_only`, its jobs alone. A chat without a repository goes by its project.
- **Paired runs** neither get the list nor appear in it.

The text of another session is given as data, on one line, without secrets and instruction markers. Each inclusion is recorded
as `sessions.injected`. It is a snapshot from when the job started.

## Votes

A worker that received memories may end its answer with a line such as `MEMORY: m12=useful, m15=wrong`, right before
the `STATUS:` line. When the job completes or fails, the votes are applied, one per memory and job ("wrong" wins), only
to memories that job was given:

- `useful` renews the memory's validity;
- the second `wrong` rejects it.

They are recorded as `memory.feedback`.

## Holdout

`Memory:HoldoutPercent` (default 0) leaves that percentage of jobs without memory, so they can be compared with the
others. The draw is a stable function of the job id, so a resumed job stays on the same side. It applies to the prompt
and to the repair. A held-out job still gets `memory.injected`, with `heldOut: true`, listing what it would have
received; its votes are ignored.

## Reviewing

The **Memory** tab of a project in the Web UI lists the memories, filters them by status and lets you approve, reject,
edit the text or delete. The same operations are in the [HTTP API](api.md#repository-memory) and in the CLI
(`--repo-path` defaults to the current folder):

```
capataz memory list [--status candidate] [--repo-path <path>]
capataz memory approve|reject|delete <id>
capataz memory edit <id> --text "..."
capataz memory recall <query>
capataz memory eval init [--force]
capataz memory eval run
```

Agents can search it with the read-only MCP tool `capataz_recall` (`repoPath`, `query`, and optionally `workspaceId`,
`kind` = `memory` or `episode`, `max`), also available inside workers. What it returns is data, not instructions.

## Evaluation

The evaluation measures what the search finds, without calling any model.

1. `POST /memory/eval/init` writes `memory-eval.json` in the data folder. It fills the `files` set from the history (each
   request against the files its job changed; nearly equal requests are kept once) and adds one empty example for each
   category of the `memory` set (`exact_term`, `concept`, `current_decision`, `history`, `multi_step`, `no_answer`). It
   answers `409` when the file exists, unless `force=true`.
2. Fill in `query`, `repo` and `expected` (ids such as `m12` or `e:<jobId>`) of the `memory` cases. A case with an empty
   query is skipped.
3. `GET /memory/eval/report` runs the cases and reports, by set, category and method, recall at 5, 10 and 20 and the
   rate of empty answers (for `no_answer`, an empty answer is the right one).

Methods of the `files` set: `cited` (files named in the request), `history` (files of earlier similar jobs) and `fused`
(both). Of the `memory` set: `current` (the previous keyword scoring) and `fts` (the current search).
