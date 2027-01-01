# Jobs: lead, subtasks, integration and repair

Milestones M2a and M2b, moved from the README.

## M2a: jobs (lead + subtasks)

A **job** is a request in plain language. A *lead* (the `claude` CLI, planning only, never editing) turns it
into a plan of **subtasks**; each subtask then runs as an ordinary task (worker edits in its own worktree,
Capataz verifies) on the same queue, so `MaxConcurrency` still bounds the whole server. Workers: `dsh`
(DeepSeek, priced per token), `codex` and `claude`. `/tasks` works exactly as in M1.

1. `plan.requested` / `plan.created`: the lead gets up to **two attempts**; the second one receives the error
   of the first (unreadable answer or validation errors). Two failures give `plan.rejected` + `job.failed`.
   `gemini` and `openrouter` plan in one call without tools: their prompt says so and never asks them to search the
   repository; what they cannot see goes in the description of the subtask, for its worker to look up.
   When an attempt runs out of turns (`Lead:MaxTurns`), Capataz writes `plan.replan` and asks once more (once per job,
   adding an attempt when it was the last one, on the escalation model) to answer from what it already read, without
   exploring. A request identical to an earlier one (same normalized prompt, repository, base commit, plan schema, allowed workers
   and lead model) reuses that job's plan instead of calling the lead: `plan.created` then has `reusedFrom` (the job
   id) and no lead attempts, so the stats count no lead call. A plan whose job failed is not reused.
   The validator checks ids, dependencies, cycles and allowed workers, and **adds a dependency** between two
   subtasks that declare the same file, or write the same resource: two files of one migrations or generated folder, or a
   package manifest and its lockfile, or what the repository names in
   [`exclusiveResources`](config.md#repository-fields-capatazjson) (reported in `addedDependencies`). `plan.created` has `firstSubtaskMs`: the time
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
   **Split of the plan** (`Capataz:Swarm:Mode`, off by default; `swarm` in the request sets it for one job). With `on` or
   `auto`, Capataz reads the last 500 commits. Files changed along with many folders are central: the lead gets their names
   and gives each one to a single subtask. Two files that changed together in at least 4 commits, and in at least half of
   those that touched either, are coupled: two subtasks without an order between them that have such a pair run one after the
   other (`addedDependencies` of `plan.created`, with the second file in `coupled`). With `auto`, the subtasks run at the
   same time only when there are 3 or more, a `testCommand`, memory for 2 workers at once, and a possible gain of at least
   `Swarm:MinSpeedup`: the work of all the subtasks divided by their longest chain, with the usual duration of each worker.
   Otherwise they run in sequence, each from the work of the one before. `swarm.decided` records the choice, the reason
   (`split`, `few_subtasks`, `no_tests`, `one_worker`, `low_speedup`) and how many run at once: the possible gain rounded up,
   at most `Swarm:MaxImplementers`. Questions, chats, races, other kinds, paired jobs that do not ask for it and plans
   written by the caller are left as they are. `auto` does not start subtasks early.
   **Free workers share the work.** A lead names the cheapest worker for every subtask. In a job split with `on` or `auto`,
   a subtask planned for a free worker starts on the free worker of the job whose quota fewest running subtasks use (reason
   `spread`), among those that still have quota. Plans you wrote or reviewed, a model you named, comparisons and workers
   that are not free are left as they are.
   **Exploration before the plan.** With `Swarm:Mode` `on` or `auto`, up to `Swarm:Explorers` read-only workers look at the
   lead's checkout at the same time, each for one thing (where the change happens, who uses it, tests, risks). They are
   `Lead:Explorer`, when set, and the free workers of the job, one per quota; with none of these, its cheapest. After
   `Lead:ExplorerTimeoutSeconds` the lead plans with what arrived; once one of them ends with something, the others get as
   long as it took, and half of the time once most did (30 seconds at least). The reports are put together without a model: a file that
   is not in the base commit goes away and what more explorers named comes first. Each run is a `scout.finished`
   (`explorer`, `explorer-2`...), preceded by a `scout.started` with `worker`, `focus` and `focusKey`. In any mode, a plan that only has exploration is not refused the first time: its subtasks
   become what the explorers look for, and the lead plans again with the result (`plan.replan`).
   **Plan that changes.** With `Swarm:Mode` `on` or `auto`, a plan of two or more subtasks may change while it runs
   (`plan.amended`; the plan of the job is `plan.created` and every `plan.amended` after it). Workers of these jobs may end
   their message with lines for the others: `NEEDS: file - why`, `TASK: missing work`, `CHANGED: symbol - what changed`,
   `FOUND: file:line - fact`. The last two, once confirmed in the worker's commit, go to the next workers as notes. The
   others, a partial status and a failure change the plan, by `trigger`:
   - `free_file`: the file is of no other subtask. The same subtask goes on, from what it did, with the file in its list.
   - `owned_file`: the file is of another subtask. The same, after that one ends.
   - `joined_file`: the other one waits for this one. A new subtask does the rest after both.
   - `partial`, `missing_task`, `failure`: a lead writes 1 to 3 new subtasks. For a failure they take the place of the one
     that failed, and only when others wait for it and the cause is not quota, credit or login. A subtask written this way
     never asks a lead again.
   - `outside_scope`, only with `Swarm:OutOfScope` `replan`: the subtask changed files it had not declared. The ones that did not
     start yet and have those files, or write the same resource, now wait for it. Files nobody else has change nothing.
   At most `Swarm:MaxAmendments` changes and `Swarm:MaxAddedSubtasks` new subtasks per job. What is refused is a
   `subtask.blocked` (`repeated`, `limit`, `protected`, `no_lead`, `invalid`, or `conflict`, see below), with `kept: true` when the work the subtask had
   delivered stays. Atomic plans, plans with a contract and jobs that verify each wave never change.
   **Merges while it runs.** In the same jobs, a subtask that ends is merged at once into `capataz/job-{id}/lane`
   (`subtask.integrated`), one at a time, and only then its dependents start. The merged commit is compiled in the background
   (`buildCommand`, or what compiles the target of `testCommand`); one check covers every merge that arrived during the one
   before. A subtask that has not started yet starts from the last commit that compiled. The whole `testCommand` still runs
   once, at the end, on the same commit. A merge that conflicts is repaired right away by a worker that wrote neither side,
   when there is another; if nobody can, the later subtask fails (`subtask.blocked`, `conflict`) and the rest goes on.
   `swarm.notice` tells what the merges showed, by `kind`: `outside_scope`, `overlap` (files of a running subtask),
   `conflict`, `build_broken` (the first merge that does not compile; the end of the job repairs it) and `stale_base` (a
   running worker that takes messages without stopping was told that files it uses changed). In any job, `resource_busy` says that a subtask waits for an `exclusiveResources`
   another one is using; its `files` are the names of the resources.
2. `planOnly: true` stops there (`job.completed` with `planOnly`, job status `planned`).
3. Otherwise every subtask whose dependencies succeeded starts. Its branch is
   `capataz/job-{last 8 hex of the job id}/{subtaskId}` and, before the worker runs, the branches of all its
   direct and transitive dependencies are merged into its worktree. In a conflict, a file only one side declared keeps the
   version of that side, and a file neither declared (both fixed a dependency) keeps the one already merged; a file both
   declared fails the subtask.
   The branches of a job are not in your list of branches: see "Where the commits are" below.
4. `buildCommand` (optional) is the verification of each subtask; without it a subtask is approved without
   verification (`task.completed` has `verified: false`). `testCommand` is optional; when given it is run
   against the integrated result (see below). Without it the job skips the final verification and repair and
   ends `completed` with `unverified: true` ("concluído sem verificação" in the Web UI).
   With `VerifyOnlyAtEnd` (the default) a subtask does not run `buildCommand` as its verification; it may still get a
   compile check (see "Warm repair" below).
5. **Failed subtask.** It takes down only its transitive dependents, marked `subtask.skipped` ("dependency X failed"). The
   others go on, also the ones not started yet, and then the job ends with `job.failed` ("subtask X failed: ...; completed:
   [...]", the first failure). Nothing is merged into your branch: results stay in the `capataz/job-*` branches, and a resume
   runs only what is missing. The whole job stops at once ("job failed" on what was pending) when nothing else could be used
   or paid for: a question, a budget or an account that ran out, the subtask of the contract, a failed wave check, or a
   `verifyAlone: false` subtask of a wave that has one.
   With `Capataz:Swarm:PartialDelivery` on (off by default), the subtasks that succeeded are integrated, tested and reviewed
   as usual, and the job ends `completed` with `missing` (the ids left out) and `partial`. Such a branch is never merged on its
   own, does not count as approved in the stats, and the job can be resumed until it is merged or discarded. A failure that
   stopped the whole job, a kind with a contract, a question or a race never delivers a part.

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

**Silent worker.** A worker with no output for 90 seconds is shown as silent (`worker.silent`, then `worker.resumed`;
`silentSince` on the subtask). At `Capataz:StuckDetection:MaxIdleSeconds` (default `600`) it is stopped, the partial
work is committed and another worker goes on from there; when there is no other, the same one gets one more try.

**Provider that refuses.** When the workers named in `allowedWorkers` run out because the provider itself refuses (quota, key,
service down), the rest of the catalog may finish a job. A chat never does this: it fails with the reason, and no worker you
did not pick spends its quota.

**Checkout changed.** Workers edit in their own worktree, so your checkout should not change while they run. Capataz
compares its files with uncommitted changes before and after each worker that writes (repairs included, also when it
fails or times out, not when it is cancelled) and, when some became dirty or changed, writes `checkout.changed`
(`worker, files, total, subtaskId?`; at most 20 paths in `files`). You may have edited them yourself, so this is only a
warning: the job goes on and nothing is reverted. Commits and merges (a change of HEAD) are ignored. Nothing is checked
when git does not answer within 10 seconds or more than 2000 files are dirty.

**Worker questions.** A running worker may ask whoever created the job, from any origin (except a deferrable job and a
round of a paired set). Answer on the question card of the Web UI, with `capataz reply <jobId> "<answer>"
[--question <id>]`, with `/reply [@id] <answer>` in `capataz chat`, over MCP (`capataz_reply_question`) or with
`POST /jobs/{id}/questions/{questionId}/reply`. Without `--question` the only pending one is answered.

**Running a subtask again.** `capataz retry <jobId> <subtaskId> [--worker <name>] [--model <m>] [--effort <e>]
[--from-scratch]`, `/retry <subtask> ...` in `capataz chat`, "Redo with…" on the agent map of the Web UI, MCP
`capataz_retry_subtask` or `POST /jobs/{id}/subtasks/{subtaskId}/retry`. It stops the running attempt and runs the subtask
again, keeping the partial work unless `--from-scratch`. Only a running subtask of an unfinished job that is not a race,
and not one in repair (`409`). A requested worker that is unknown or cannot run (disabled, no executable, no balance) is
refused with `400` and nothing is written. `--model` without `--worker` keeps the current worker (a model belongs to a
worker); only `--effort`, or no option, goes to the next worker of the policy. If the policy refuses the requested worker
(budget), the current one runs it again; with a quota used up in a job of automatic workers, the policy may put another.
The stopped attempt is logged as `task.failed` with reason `retry requested` before the new `subtask.scheduled`; if it
succeeds at the moment of the request, its result stands and nothing is run again.

**What the next worker is told.** When another worker takes over unfinished work (quota, silence, a retry, the resume of the
job), its prompt has a record of up to the 3 last attempts, written by Capataz from the events and the activity log: why each
stopped, the commit of its work, the last result of each command it ran (up to 8; the ones that only read are left out, and
a result older than the last edit says so) and its last message, marked as its own word. Secrets are masked and the texts are
cut; the transcript is never sent. What you sent to a running worker (`/corrigir`) goes to every later worker of that subtask and
to its repair, as part of the request. Decisions the worker did not write in its last message are not recovered.

**Unfixed blocking findings.** A job may end `completed` with blocking findings of the critic that nobody fixed
(`unresolvedBlocking`). The final card of the Web UI warns and its main button is "Fix", which continues the job with the
findings; the CLI and MCP (`nextStep`) say the same (`capataz run --continue <jobId> "fix the critic's findings"`).

The job state has `status` (`planning`, `planned`, `running`, `completed`, `failed`, `cancelled`), `plan`,
`addedDependencies`, `planAttempts`, `subtasks[]` (`status`: `pending`, `queued`, `running`, `verifying`,
`succeeded`, `failed`, `skipped`, `cancelled`, plus `taskId`, `branch`, `commit`, `tokens`, `costUsd`,
`durationMs`, `reason`), `tokens` (lead + workers), `leadCostUsd`, `workerCostUsd`, `estimatedCostUsd`,
`durationMs`, `reason`, `completedSubtasks`, `decision`, `noChanges`, `doneOutside`, `partial` (also on each subtask), `contextCut`
and `behind` (see "Conversation context", "Partial delivery" and "Remote behind warning"; the items of `GET /jobs` have
the last three too).

**Events.** The job stream (id = job id) has `job.created`, `plan.requested`, `plan.replan`, `plan.early_dispatched`,
`plan.early_discarded`, `plan.created`, `swarm.decided`, `plan.amended`, `plan.rejected`,
`subtask.scheduled`, `subtask.skipped`, `subtask.blocked`, `subtask.integrated`, `swarm.notice` and one terminal `job.completed` / `job.failed` / `job.cancelled`.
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
| `Capataz:Lead:Primer` | `false` | Claude lead only: send the stable part of the prompt (rules, format, repository map) once in a persisted primer session per commit and flags, and fork it (`--resume <id> --fork-session`) for each plan, so the prefix is read from the prompt cache. Measured on 10/12/2026: a fork read 49 056 cached tokens and wrote 22, while a fresh call with the same text wrote 25 487. A plan never waits for the primer: while none is ready it is created in the background and the plan runs as a plain call. The first plan that forks the primer records its cost; a lost session falls back to a plain call |
| `Capataz:Lead:PrimerTtlMinutes` | `50` | How long a primer is reused; keep it under the prompt-cache lifetime |
| `Capataz:Lead:Provider` | `claude` | `claude`, `codex`, `dsh` or `gemini` |
| `Capataz:Lead:Fallback` | `codex` | Lead used when the budget refuses the Claude call (or when Gemini key is unavailable); unset = no fallback |
| `Capataz:Lead:EscalationProvider` | unset | Provider used from the 2nd planning attempt onwards (or immediately when `EscalatePriorFailure` is on and a direct job failed), e.g. `claude` when `Provider` is `dsh`, `codex` or `gemini` |
| `Capataz:Lead:EscalatePriorFailure` | `true` | Starts on `EscalationProvider` when planning a job that already failed a direct run |
| `Capataz:Lead:CodexModel` | unset | Passed as `-m` to the Codex lead |
| `Capataz:Lead:GeminiModel` | unset | Model override for the Gemini lead (defaults to `Capataz:Gemini:Model`) |
| `Capataz:Lead:GeminiGoogleSearch` | `true` | Enables Google Search grounding inside the Gemini lead. Off in `config/base.json`: a free key answers 429 to every request with it, and with `Gemini:FreeTierOnly` the lead then asks again without it |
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
| `Capataz:Lead:GeminiFreeTimeoutSeconds` | `60` | Limit of one plan on free Gemini models when there is a `Fallback` (overloaded, they stay silent for minutes); `0` = `TimeoutSeconds`. With free models and a `Fallback`, when `Gemini:Model` cannot answer a simple task is planned by `Gemini:RouterModel`; any other goes to the next full models of `Gemini:FreeModels` when only the quota is out (then also to `Gemini:RouterModel` when the `Fallback` is OpenRouter with free models only), and then to the `Fallback` |
| `Capataz:Lead:StreamPlan` | `false` | Starts root subtasks while the Claude lead is still writing the plan, and reconciles them with the final plan (`plan.early_dispatched`, `plan.early_discarded`; see the job flow) |

**Cheaper lead.** Planning is most of a job's cost, so the lead defaults to Sonnet with medium effort, and Opus is
used only for retries. With `Provider = claude`, `Fallback = codex` keeps jobs planning when the Claude budget refuses
the call (`plan.requested` records which lead ran and its model). With the router disabled, the classifier (`AutoSkipPlan`) skips the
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

**What is left.** A worker that ends with `STATUS: partial - <what is left>` makes the job `partial`. Except in a `code` job, a
repair of the integration says it again, and what it says replaces what the workers said (`partial` in `repair.finished`, empty when
nothing is left); when it says nothing, or is undone, the earlier text stays.

**Context packet.** The worker prompt of a change carries the files it needs, so that the worker starts editing instead
of reading: the files the subtask creates or edits, then the ones the lead listed in `contextFiles`, read at the base
commit and with line numbers, then the repository map lines of their folders. A file changed by a subtask it depends on is
only named, since its copy would be stale; what does not fit is listed by name. A repair, a question and a worker whose
window is too small for it get no packet. See `Capataz:ContextPacket` in `docs/config.md`.

**Warm repair.** A subtask whose check fails goes back to the **same worker in the same worktree** before the repair
ladder: `task.warm_repair` (attempt, command, output tail), a new run with the request, the last 60 output lines and
"fix only what the output shows", a new commit, the test guard again and the check again. A worker that can resume its
session (`IResumableWorker`) gets only the failure, in that session. `Repair:WarmAttempts` (default `2`, `0` turns it off)
limits the rounds; there is none after a step limit, a failed dependency install or a check that timed out, nor with
less than 30 s of the worker's time left. `worker.started` / `worker.finished` are written once per round, each with its
own tokens and cost. What is checked:

- With a verification command, that command. When it still fails after the last round, the subtask fails and goes through
  the repair ladder below, as without warm repair.
- Without one (`VerifyOnlyAtEnd`), a compile check, when `Repair:WarmCompileCheck` is on and the subtask has
  `verifyAlone`: `buildCommand`, else what `testCommand` gives (`dotnet test X` -> `dotnet build X`, `cargo test` ->
  `cargo check`, npm/pnpm/yarn -> the `typecheck` script of the root `package.json`; any other command has no check). It
  never rejects a subtask: when it still fails, the subtask is delivered unverified and the integration decides.

A round that changes nothing, times out or fails leaves the earlier commit as the result. A round that skips a test or
weakens one fails the subtask, with or without a verification command.

**Where the commits are.** The branches of a job (`capataz/job-…/<subtask>`, `capataz/job-…/integration`) are refs under
`refs/capataz/`, outside `refs/heads/`, and its worktrees stand on a detached HEAD: `git branch` does not list them and `git gc`
keeps their commits. The name still works wherever git takes a revision (`git diff main capataz/job-…/integration`,
`git merge capataz/job-…/integration`); to have a branch of your own from it, `git branch my-name capataz/job-…/integration`.
Discarding the job deletes them. A pull request creates the branch on the remote only. Jobs of earlier versions, which had
real branches, go on working in them, and those branches are only deleted when their job is discarded or starts over. A task
created through `/tasks`, without a job, still leaves a real `capataz/{taskId}` branch.

**Resume.** A job that is running when the server stops is marked `failed`: by the server itself when it is stopped
(`interrupted (server shutting down)`), or at the next start when it crashed (`interrupted`). `POST /jobs/{id}/resume`
(`capataz resume <id>`, or the **Retomar** button in the Web UI) runs it again in the same job: it writes `job.resumed`,
reuses the saved plan (no new lead call) and keeps every subtask whose branch still points at its commit; the rest
start over, after their leftover branches (and a half-built integration branch) are deleted. A job interrupted before
its plan was ready is planned again, and one interrupted while it was still being prepared (`interrupted: preparing`, no
`job.created` yet) is prepared again from its request. A job that was cancelled or failed for another reason can be
resumed too, except one cancelled or failed during its preparation, over its budget or escalated to another job (`409`).
So can a partial delivery (`missing`), which runs only what was left out and builds the integration branch again.

With `Capataz:AutoResumeInterrupted` on, the server does this by itself when it starts, for the jobs a crash or a clean stop
interrupted. After a clean stop only the jobs of the run right before are resumed: `last-start.txt`, in the data directory,
keeps when that run started. Without the file (the first start after an update), those of the last 24 hours are.

A subtask that had partial work committed when the job stopped (a worker that ran out of quota or failed on its
provider) keeps its branch, and the worker that takes it on resume carries on from it. A job that was waiting for a
quota to come back (`plan.waiting` or `subtask.waiting`) when the server stopped is resumed by itself when the server
starts, with or without `Capataz:AutoResumeInterrupted`.

**Pause.** `POST /jobs/{id}/pause` (`capataz pause <id>`, the `capataz_pause_job` tool or the **Pausar** button) stops a
running job to go on later: it writes `job.pause.requested` and cancels. The job ends `cancelled` with `paused: true`, and
resume continues it, keeping the subtasks that have their commit (one paused while being prepared is prepared again). A
paused job is never resumed by itself.

**Waiting for another job.** `waitFor` in `POST /jobs` (and in `capataz_create_job`; `capataz run --after <id[,id]>`) lists the
jobs that must get there first, and `waitUntil` (`--until`) says where: `completed` (the default), `verified` (its tests ran and
nothing of its plan is missing) or `merged`. A job that ends with no branch, such as a question, counts as merged.

- **Base.** With `continuesFrom` (`--continue`) naming one of those jobs, the new one starts from its result. Without it, it
  starts from `baseRef`, read when the wait ends: with `merged`, that is your branch after the merge.
- **When the other job does not get there** (it failed, was cancelled or discarded, or no longer can meet the condition), this
  one does not start: it ends `failed` with `failureKind: wait_failed` and the reason. Resume makes it wait again. A paused
  or interrupted job, and a plan not approved yet, may still go on, so they are waited for. One that was replanned
  (`escalatedTo`) is followed to the job that replaced it.
- **While it waits** it uses no worker and no quota, and does not hold back a deferrable job or a restart. The job has
  `waitsFor: { jobs, until }` and `deferred: true`, and the wait goes on after a restart of the server. Cancel ends it;
  `POST /jobs/{id}/release` (`capataz release <id>`, `capataz_release_job` or **Começar agora**) starts it at once, unless it
  continues a job that has no result yet. `job.ready` records the end of the wait.
- **Cycles** cannot be written: only a job that already exists can be named, and a wait never changes. A request that could
  never start is refused with `400`. A chat cannot wait.

**Pausing a project.** `POST /workspaces/{id}/pause` (`capataz workspaces pause <id>`, `capataz_pause_workspace` or **Pausar** in the
project) stops a project from using any model, with an optional `reason` and an optional `until`, when it goes on by itself.

- **New jobs**, questions and chats included, are accepted and wait: `deferred: true` and `deferredReason: project_paused`. Cancel
  takes one out of the queue.
- **Running jobs** finish (`running: finish`, the default) or are paused with the project (`running: pause`).
- **Automatic tasks** skip it: the refresh of its instructions, its repository memories and the pull request loop. Automatic
  resume leaves its interrupted jobs for when it goes on.
- **Refused with `409`**: resume, execute plan, sync with the base and the manual refresh of the instructions. Reading, history,
  diff and merge keep working.
- **When it goes on** (`POST /workspaces/{id}/resume`, or the date), the queue leaves one job at a time, the oldest first: each
  starts when the one before it ended, and the usual limits apply. The jobs paused with the project are resumed in the same line.
- The pause is saved and survives a restart. The other projects, and the jobs of the same folder outside a project, are not
  affected.

**Automatic resume** also covers a job that an earlier start did not bring back, for up to 24 hours after its
interruption. A job resumed 3 times in a row without getting anywhere is left for you.

**Nothing is done twice.** The key of each step that changes git is written into git itself, so a crash between the step
and its event does not repeat it:

- **Subtask commit:** it carries the `Capataz-Task` and `Capataz-Subtask` trailers, so a commit with those trailers whose
  task was verified is kept on resume even when its `succeeded` event never landed.
- **Merge into your branch:** its message carries `(Capataz job <id>)`. A merge of the same job whose merged side has the
  same files as the branch is not made again: the merge answers `merged` with the earlier commit. This covers the
  rebuilt integration branch of a resumed job: another commit with the same files.
- **Your branch advanced:** a completed job is not merged into commits it was not verified with. The merge answers `outdated`,
  leaves your branch where it is and starts the sync with the base, which runs the tests again; merge again when it ends.
- **Push:** it is already idempotent in git, since pushing a commit the remote has changes nothing.

**Limitations.** Parallel subtasks must not touch the same files; the validator serializes them when the lead declares it,
but an overlap between two that declare the same file fails the dependent subtask with a merge conflict. Costs are estimates: the lead's
cost is what the CLI reports, a DSH cost comes from the configured price table.

**Acceptance (2026-11-24, details in [docs/M2a-acceptance.md](M2a-acceptance.md)).** Real lead and real
DSH workers on the M0 test repo: planning only cost US$ 0.41 with the default lead and US$ 0.16 with
`Lead:Lean=true` (same quality, 27 s versus 29 s). A real job (lean lead, 2 parallel DSH subtasks, `dotnet build`
as verification) completed in 55 s for US$ 0.147 (lead 0.143, DSH 0.004), left two `capataz/job-*` branches and
peaked at 121.6 MB for the server and about 800 MB for the whole process tree (sampled). 101 tests pass.
(The DSH `final` line with `reason` as an object is parsed since M2b.)

## M2b: integration, job verification, repair and escalation

After every subtask succeeds (and the job is not `planOnly`), Capataz does the rest without asking the lead to
review anything: **the tests are the judge**.

1. **Integrate.** The integration branch, `capataz/job-{8 hex}/integration`, is created from the base commit in its own
   worktree and the subtask branches are merged into it in plan order (`integration.started`,
   `integration.merged` or `integration.conflict`). Your branch and the repo's main are never modified;
   the delivery is the integration branch plus its diff.
2. **Verify.** The job's `testCommand` runs on the integration commit in a clean worktree, with a timeout
   (`job.verify.started` / `job.verify.finished`). When it fails at the dependency install (npm/pnpm/yarn install or the
   `dotnet restore` it runs first), the same install is tried at `baseCommit`, install only: if the base fails too, the
   job ends with reason `the base commit already fails the dependency install` (`failureKind: "needs_human"`), with no
   repair and no replan. Tests are checked the same way (`dotnet test` and pytest only): when every failing test
   also fails at `baseCommit`, the job ends with reason `the same tests already fail at the base commit`
   (`needs_human`, no repair). Not for a bug-fix request or one that names the test. The critic's review and the repro check, when the job has them, start at the same time on the same
   commit (`Capataz:SpeculativeReview`, default `true`; the repro check waits when `MaxConcurrentVerifications` is `1`).
   If the commit is not accepted they are cancelled before the repair or the end of the job (`critic.finished` with
   `skipped: "cancelled"`) and run again on the repaired commit. A repair of what the critic blocks still happens only
   after the verification. For a kind with stages (types, geometry...), the critic is told which ones the commit passed, so that it does
   not report what they prove, and with `Capataz:Critic:AutoRepairBlocking` its repair must pass them again, or it is undone.
   A critic that cannot run (disabled, its executable missing, paused after failures, without budget) is not called, and the other of
   `Capataz:Critic:Provider` and `FallbackProvider` reviews. When neither does, `reviewSkipped` has the reason of each.
3. **Repair ladder.** A subtask whose build fails or that changed nothing and gave no answer, a merge conflict or a failing job
   test is repaired in a worktree at the failing point: rung 1 is a cheap worker (default: the one that failed)
   for `Rung1Attempts` tries (never `claude`: that goes straight to rung 2). With `CrossModelRung1` (on by default), a
   subtask that changed nothing, looped or hit the step limit goes to another worker instead, `claude`'s too; it stays
   within `allowedWorkers` when the request named them. Rung 2 is the `ClaudeWorker` (`claude -p`, file tools confined to the worktree, no
   shell) for `Rung2Attempts` tries, at most `MaxClaudeCalls` per job. The backend commits and re-runs the same
   check; the worker only edits (`repair.started`, `repair.finished`, `escalation.started`). The history may swap the
   first rung-1 worker for one that clearly succeeds more often. What a worker said in an attempt that changed nothing
   is `said` in `repair.finished` and is given to the next one. The ladder stops early (`needs_human`) when an attempt
   asks for files outside the allowed list, or two different workers say nothing needs changing. In the repair of a
   subtask that changed nothing, a declared `no_change` or `done_outside` completes it.
   When the Claude CLI answers that its login expired, the ladder makes no other Claude call and the job's reason says so
   (category `auth`, `failureKind: "needs_human"`); the worker's circuit stays open for 5 minutes, then one call tries again.
   When the last attempt found the quota used up and the provider said when it comes back (`retry-after` in the reason of
   `repair.finished`), the repair waits for it, at least `Admission:PollSeconds` and at most `Admission:MaxWaitHours` in all, and
   the ladder starts again; `repair.waiting` says so, once, with the reason and the time of the next try. A repair that a review
   asked for in a commit that already passed its stages waits at most 30 minutes: after that the commit is delivered as it is, as
   not approved by the review.
4. **Outcome.** Success: `job.completed` with `integrationBranch` and `integrationCommit`. Otherwise
   `job.failed` with `failureKind: "needs_human"`, the last test output, and all branches preserved.

### Test strength

With `Capataz:TestStrength:Enabled` (off by default), a job that has a `testCommand` and whose request asks for tests to
be written gets one more check, after the critic and the repro check, on the final commit. For each new or edited test
file, the code it covers is found by name (`FooTests.cs` → `Foo.cs`; `foo.test.ts(x)` and `foo.spec.ts(x)` →
`foo.ts(x)`); without a single match, the file is left out. That code is then broken on purpose, one place at a time, up
to `MaxMutants` places outside comments and strings: a comparison is changed (`<` to `<=`, `==` to `!=`), `&&` to `||`
or `true` to `false`. Each break is a throwaway commit in a worktree of its own; neither the job's branches nor your
checkout are touched. The tests run first on the unchanged commit and then on each break: a failing run means the break
was caught; a break that does not compile or times out is not counted.

`job.test_strength` (`testStrength` in the job state) reports `outcome` (`strong`: every break was caught; `weak`: some
survived; `skipped`: nothing to break; `error`: nothing could be measured), `tried`, `caught` and `survivors`
(`file:line: original -> replacement`). It only informs: it never fails the job nor holds the auto-merge.

| Method | Path | Result |
|---|---|---|
| `GET` | `/jobs/{id}/diff` | `text/plain`, `git diff {baseCommit}..{integration branch}`; `404` without an integration branch, `409` while the job runs |

The job state adds `integrationBranch`, `integrationCommit`, `suggestedMergeCommand` (`git merge <branch>`, only
when completed), `lastTestOutput`, `failureKind` and `costByRole` (`lead`, `workers`, `escalation` = Claude
worker, `repair` = rungs 1 and 3, `scout`, `review` = the visual and text reviews of the delivery); `estimatedCostUsd` is their sum. The `ClaudeWorker` is also registered as the `claude`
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
| `Capataz:Repair:ShrinkOnFailure` | `true` | When a subtask of a code job fails for good and it ran out of time or steps, or has three files or more, a lead splits it into two or three smaller ones that take its place. Works with `Swarm:Mode` off and in a job of one subtask, also one that skipped the lead; not in an atomic plan, a team or a race. Counts in `Swarm:MaxAmendments` |
| `Capataz:Router:Bandit:Pacing` / `PacingEta` / `LambdaMinPerUsd` | `false` / `0.5` / `0.1` | Daily pacing of the bandit's cost weight to the money budget |
| `Capataz:Router:Bandit:KnnPrior` / `KnnK` / `KnnMaxWeight` / `KnnMinSimilarity` | `false` / `10` / `3` / `0.2` | Contextual prior of the bandit from the most similar past tasks (see "Bandit kNN prior") |
| `Capataz:ClaudeWorker:Executable` / `Model` / `Lean` / `TimeoutSeconds` | `claude` / `sonnet` / `true` / `600` | The `claude` worker (direct jobs and escalation) |
| `Capataz:ClaudeWorker:ChatModel` / `ChatEffort` | `haiku` / `low` | Model and effort of a chat that asks for none; empty = `Model` and the default effort of the CLI. A chat also gets a short system prompt in place of the one of Claude Code, and no file tools when it has no folder and no project |
| `Capataz:ClaudeWorker:MaxBudgetUsd` | unset | `--max-budget-usd` for each `claude` worker run; a run stopped by it ends like a step limit (partial work kept, verification decides; `StuckOrMaxSteps`, no health penalty), never as a billing failure |
| `Capataz:ClaudeWorker:ResumeSessions` | `true` | Keeps the `claude` worker's session so a follow-up message can resume it; `false` starts a new session on every run |
| `Capataz:ClaudeWorker:LiveSessions` / `LiveIdleSeconds` | `true` / `600` | Chat only: the conversation's `claude` process stays alive (`--input-format stream-json`) and the next message of the thread goes to it, without starting the CLI and its MCP servers again. It is kept under the session id it answered with and found by the next message that resumes that session with the same arguments (MCP servers, model, folder); otherwise the run starts a new one. Closed after `LiveIdleSeconds` without use, on a failed, cancelled or compacted turn, and when the server stops |

**Acceptance (2026-11-24, [docs/M2b-acceptance.md](M2b-acceptance.md)).** 144 tests pass (3 real-CLI tests
skipped without `CAPATAZ_REAL=1`). Real runs: happy path with real lead and DSH completed in 57 s for US$ 0.245;
a repair that escalated to the real `ClaudeWorker` completed in 14 s (US$ 0.017 for the escalation); cancelling a
real DSH subtask left no live child process and no worktree. Peak RAM was not measured reliably.

## Folders without git

A job normally needs a git repository. With `Capataz:PlainFolders:Enabled` (off by default) and `adoptFolder: true` in the
request (`capataz run --adopt-folder`, the `adoptFolder` argument of the MCP tools, or "use this folder anyway" in the web
UI), a folder without git is **adopted**. Without both, the request is rejected as before and the message says how to adopt.

**What is adopted.** The folder named in the request, as a whole. Validation only reads it; when the job is prepared,
Capataz turns it into a repository and commits its state, and the job starts from that commit (`folder.adopted`, with the
folder, the commit, whether it was initialized now and how many files were too large). Every later job on the same folder,
questions included, commits the state again first, so it sees what you changed meanwhile. `baseRef` must be `HEAD` on the
first one: there is no history yet.

**Where the history lives.** In `folders/<hash of the path>` of the data directory. The folder only gets a one-line `.git`
file pointing there. No remote is ever created, so a `git pull` or `git push` request on such a folder fails.

**What is refused.** The root of a drive, your user profile and its standard folders (Documents, Desktop, Downloads,
Pictures, Videos, Music), a folder with more than `Capataz:PlainFolders:MaxFiles` files, a folder that already has a git
directory of its own, and a folder Capataz cannot write to.

**What stays out of the commits.** The output globs of the job's kind (or of `.capataz.json`), `node_modules/`,
`.capataz/`, `out/` and every file larger than `Capataz:PlainFolders:MaxTrackedFileMb`. Your own `.gitignore` applies too. The
outputs of a `general` job are the exception: they are committed ([kinds.md](kinds.md#where-a-general-job-delivers)).

**Large files.** The worktree of a subtask that changes files, or of a repair, gets a copy of the files left out for their
size, up to `Capataz:PlainFolders:MaxCopiedFileMb` each. A larger one is a hard link (or a copy too, when a link is not
possible: another volume, for one). A link is the same file: a worker that edits it in place changes the one in your folder.
Capataz checks the size and the date of those originals after each run; when one changed, the run fails with
`original file changed during the run: <file>` and is not repaired; in a repair, that ends the job. The change may also come
from another run or from you. Capataz does not undo it. The clean worktrees that only verify always use links.

**Merge and delivery.** A merge you ask for commits the state of the folder first, so what you changed while the job ran
does not block it (the same lines changed on both sides are a conflict, and nothing is merged). After a merge, the latest
version of each `final` artifact of the job is copied into the folder (`artifacts.exported`: the files written, kept and
skipped). A file of the same name with another content is renamed to `<name>.anterior<ext>`, replacing an earlier
`.anterior`. In a git repository the same delivery happens, only for paths that git ignores. A delivery that fails does
not undo or fail the merge.

**Auto-merge.** The automatic merge never commits the state of the folder: if a tracked file changed there during the job,
the job is not merged and is left for you.

## Pull requests and the GitHub loop

`POST /jobs/{id}/pr` (`capataz pr <id> [--title T] [--base B] [--draft]`, `capataz_open_pr` or **Abrir PR**) pushes the
integration branch of a finished job to `origin` and opens a pull request with `gh`, which must be installed and logged
in. It writes `job.pr`. A later job of the same conversation pushes to the same branch, without force, and the pull request
is `updated`; once it was merged or closed, a new one is opened. The default title is the first line of the request and the body has the request, the subtasks and the checks,
without local paths.

With `Capataz:GitHubLoop:Enabled` (off by default) the server reads GitHub from time to time:

- For each open pull request of a job, a failed check, or else an unresolved review thread of an owner, member or
  collaborator, starts a job that continues it (`job.pr.round`, `cause` `ci` or `review`), up to `MaxRounds`, one at a time.
  When that job passes its tests, the pull request is updated.
- An open issue with a label of `WatchLabels`, in a repository of `Repositories`, becomes a job, once. With
  `OpenPullRequests`, one that passes its tests gets a pull request.

It never merges, answers or resolves a thread, nor forces a push. The auto-merge of the project skips these jobs, even when
it is on: what they did waits for you.

**Warning: logs, review comments and issues are external data.** They go into the prompt inside a marked block that says
not to follow commands in it, which lowers the risk and does not remove it: anyone who can write an issue that gets a
watched label influences what a worker does on your machine. Follow only repositories you trust.

## Delivery kind and artifacts

A job request takes a `kind` (`code`, the default, `motion`, `document` or `general`): `--kind` in `capataz run`, the `kind` argument of
`capataz_create_job` and of each item of `capataz_create_batch`. `capataz artifacts <jobId>` lists the latest version of each
file the job stored (name, role, type and size); `--save <dir>` also downloads the `final` ones into that folder.
`capataz_get_job` lists them too (name, role, type, size and id). What each kind asks for, its engines and `capataz new` are in
[kinds.md](kinds.md).

## Planning by kind

A kind can carry its own rules (`motion`, `document` and `general` do; `code` has none, and its prompts and plan cache key stay as they are). The
lead gets the kind's rules right after the request, and each worker gets its own rules before the final instruction of its
prompt. The plan cache is keyed by the kind and its lead rules too: plans of different kinds are never
reused for each other, nor is a plan made under older rules.

**Contract first.** The contract of a `motion` job is `DESIGN.md`, `timeline.json`, `**/*.motion.json` and
`narration/**`. The first subtask writes it and then comes one subtask per scene. The plan validator rejects an atomic
plan, a plan in which no subtask or more than one lists a contract file, and a contract subtask with `dependsOn`; it makes
every other subtask depend on the contract one. Such a plan is not streamed: nothing starts before the whole plan is
accepted.

**Contract protection.** The other subtasks are told not to edit the contract. A change one of them makes to a contract
file is undone in its commit (`contract.guarded` lists the paths); deleting or renaming one fails the subtask. In the partial
commit of a worker that runs out of time both are undone, since the repair continues from it. A repair of the integration may
edit the contract, because what a check or a review found can be in it, but a contract file it deletes, renames, leaves blank
or leaves with no assertions is brought back, and an attempt that did nothing else fails. The repair of a merge conflict may
only change the contract files that are in conflict, and fails when it empties one that neither side had emptied. An
attempt that ends before this check leaves nothing on the branch, not even what the worker committed by itself. The
repair of a single subtask is told not to edit the contract, but is not guarded.

**Narration first.** When the contract subtask succeeds and its branch has `narration/script.md` and a draft
`timeline.json` (scenes with `anchors`, no `start` or `duration`), Capataz narrates the script, aligns the words
(`hyperframes tts` and `transcribe`), writes the measured times into `timeline.json` and commits on that branch
(`contract.prepared`). The subtasks that depend on it start only afterwards, from that commit. A command that fails or
times out, or a sentence that is not found in the audio, fails the contract subtask with a `narration: ...` reason and the
ones that depend on it are skipped, without a repair. A draft timeline has no check stage yet. Voice and language come from
`narration` in `.capataz.json`. A repository that ignores `*.wav` leaves `narration/voice.wav` out of the commit.

With `skipPlan` the single subtask owns the contract and everything else: the narration is bound after the scenes are
already written.

A resumed job that redoes the contract subtask narrates again: what says the work is done is the bound timeline on the
branch. A resumed job that keeps the contract subtask binds its timeline before anything else starts, so a server that
stopped while the narration ran does not let the scenes start from the draft; when that narration fails, the job fails
and the other subtasks are skipped.

## Check stages

A kind can ask for stages beyond the job's test command. A `code` job has none, except the optional
[browser stage](kinds.md#browser-stage): without it, it runs no stage and writes no `check.*` event. A `motion` job takes its stages from the engine (`engine` in `.capataz.json`, else `hyperframes` or `remotion` in
`package.json`) and from `timeline.json`, both read at the commit being checked; when either is missing or invalid, a
single blocking `setup` stage fails saying what is wrong. With `Capataz:ValidateCommands`, a `motion` job also stops before
the lead when `npx`, `Capataz:Media:FfmpegPath` or `Capataz:Media:FfprobePath` cannot be found, and a `document` job when
the program of its engine cannot (`typst`, or `npx` for Marp). The stages of a `document` job come from its entry file.
Those of a `general` job are always the same two, `outputs` and `facts`, and run no command.

Each stage runs in a clean worktree of the commit and writes `check.started` and `check.finished`, with its findings
(`blocking`, `warning` or `note`) and the files it collected. It passes when the command exits with 0 and no finding is
`blocking`; the first blocking stage that fails stops the ones after it.

- **`subtask`**: the commands of these stages are the check of a subtask that has no build command.
- **`integration`**: run once the test command accepts the integration commit, before the review result counts. Blocking
  findings go to a repair and the stages run again, up to `Capataz:Checks:MaxRepairRounds` (default `3`) repairs. The
  review then looks at the repaired commit.
  - A repair never makes the delivery worse: commits are compared by the stages they clear, then by fewer `blocking` findings,
    then by fewer warnings. A repair strictly below the best commit so far is discarded: the integration branch goes back to
    that commit, and the next repair starts there, told what the discarded one broke. A tie is kept. When the repairs run out,
    the branch is left at the best commit. "Best" looks only at the stages, not at the result of the `testCommand`; a stage that
    failed with no readable finding (it broke or ran out of time) counts as the worst.
  - The same holds for the attempts inside one repair, when the stage reports findings: one that leaves the stage worse is taken
    off the branch before the next attempt. The warnings in `Checks:PromoteWarnings` count as `blocking` there too, and an attempt
    that leaves a `blocking` finding failed, even when the stage's command exits 0. With `Capataz:Repair:CleanCrossFamilyReset`, an attempt of another model family
    builds on the previous one only when that one left the stage strictly better; after any other, and in every repair not compared
    this way (subtask, test, conflict), it starts from where the previous attempt started.
  - What was recorded of a discarded commit does not stand for the delivery: `repair.undone` says where the branch went back to, the
    files kept from the discarded commit are pruned, and the stages and the last test run of the commit that stayed are recorded
    again.
  - A job cancelled during or after a repair leaves the branch at the best commit so far.
  - A repaired commit that passes the stages must also pass the job's `testCommand` before it is accepted
    (`job.verify.started` / `job.verify.finished`; `reused: true` when the repair itself was already verified with that
    command). A failure there is repaired like any other, within the same `MaxRepairRounds`.
- **`final`**: run after the review and before the auto-merge. The videos they produce are inspected with `ffprobe` and
  `ffmpeg` against `timeline.json` (the `media` check: duration, size, frame rate, black and frozen stretches). When only the loudness is more than
  3 LU away from `Media:LoudnessTargetLufs`, `ffmpeg` levels the sound and the result is kept as the next version of the video, with the picture
  untouched. A failure
  gets one repair and one more render (none with `MaxRepairRounds` `0`), and the same commit is not rendered twice. The
  repaired commit must also pass the `testCommand`, with no repair left if it does not; one that renders worse than the
  commit before it is taken off the branch.

A job whose `integration` or `final` stages still fail ends as `job.failed` with `failureKind: "needs_human"` and the last
findings. When a stage needed a repair, `integrationCommit` of the completed job is the repaired commit; a repair of the
`final` stages does not run the earlier stages or the review again.

## Visual critic

A kind with a visual rubric (`motion`, `document`) also has a model look at what was rendered. The end of such a job runs in this
order: test command, `integration` stages, visual critic or [text critic](#text-critic), diff critic, `final` stages, auto-merge. A `code` job skips the
visual step and writes no `visual.*` event.

The stills the `stills` stage kept are put together in one contact sheet, or two for a film (`Capataz:Checks:ContactSheetFrames` of them in each at
most, a frame per scene first, the middle one or another that is not its entrance, then the last frame of the film, then two more of each scene over 4 seconds; the pages, in a document) and sent with the request, the rubric, the commit's `DESIGN.md`, when
there is one, and up to 3 images attached to the project (PNG, JPEG or WebP of at most 5 MB each) as reference, to a
provider that accepts images (`Capataz:VisualCritic`, see `docs/config.md`). It writes `visual.started` and
`visual.finished`; with no provider available, only `visual.finished`.

A `blocking` finding gets a repair (none with `Capataz:Checks:MaxRepairRounds` `0`), the `integration` stages and the `testCommand` decide on the
repaired commit, with repairs of their own as above, and the visual critic looks at it again: each look writes its own `visual.*` events, and the last one counts.
The `warning` findings of that look go along as secondary; alone, they start no repair.
When the diff critic then has the commit repaired, the visual critic looks at the result as well, since that repair may move what is on screen.
There are at most two of these repairs (one with `MaxRepairRounds` `1`), and a third, with `MaxRepairRounds` `3` or more, when the second left `blocking` findings in fewer scenes. When a repair fails or changes nothing, the job
ends as `job.failed` with `failureKind: "needs_human"` and the findings. When a repair was made but the stages or the
`testCommand` can no longer pass, it is undone: the branch goes back to the commit that had passed them, which is delivered with
`unverified: true`, since its last look still blocks it. A cause only the user can fix still fails the job.

A repair can also make the delivery worse. When the look at the repaired commit has `blocking` findings in more scenes than the one before
(for a text, more findings; several remarks on one scene count once), the repair is undone: the branch goes back to the commit before it, and its `*.finished` event is written again, without cost or tokens,
so that the last one is about what is delivered. One more repair starts from there, told that the earlier one was undone; when it is worse
too, that commit is delivered with `unverified: true`. Otherwise the repaired commit stays. A look that did not happen is not compared.

When the provider fails or gives no review, `Capataz:VisualCritic:FallbackProvider` is asked. A provider paused after failures
or without budget is not asked; with none left, the review is skipped and `skipped` says why for each. A review that was made
counts in the budget and in the statistics as `visual-critic`.

An approved review with the `geometry` stage passed verifies the job, also without a `testCommand`. A visual review never fails
a job by not happening. The job completes with `unverified: true`, even with a passing
`testCommand`, when:

- there was no review: the critic is disabled, no available provider takes images, there were no stills, the contact
  sheet could not be built, or the provider failed (`visual.finished` says why in `skipped`);
- the last look still has `blocking` findings, after the last repair;
- no `geometry` stage passed: the approval of a model alone verifies nothing.

A job that ends this way is never merged automatically: `job.auto_merge` is written as skipped, with the reason
"the visuals were not verified".

## Text critic

A kind with a text rubric (`general`) has a model read the text it delivers, at the same point of the job. It works as the
visual critic does: the same repairs (at most two, a third when the second left fewer findings that block, and one more after one that was undone; undone when the stages or the `testCommand` can no longer pass, or when the critic then has more findings that block than before), the same
fallback provider, and the same rule for a provider paused after failures or without budget. Any provider serves
(`Capataz:TextCritic`, see `docs/config.md`). Each look writes `text.started` and `text.finished`; with no provider, only
`text.finished`. A review that was made counts in the budget and in the statistics as `text-critic`.

It gets:

- the request, with its issues, the earlier conversation and what was sent to the workers while they ran;
- the `.capataz-work/BRIEF.md` of the commit or, without one, the `BRIEF.md` of its root;
- the `final` outputs the job added or changed;
- the project's instructions and its text attachments, as sources;
- the text files of the folder that the request names, as they were before the job: by path, by a name only one of them has, or by
  a folder with a slash at the end ("atas/", from the root), which stands for the text files in it. At most 40, and never one whose
  path looks like a password file.

The other files of the folder, attachments that are not text and web research are only named, and the critic is told that not
finding a fact is no proof that it was invented: one that may come from them is at most a warning. A specific fact that nothing can
explain blocks. A gap the text declares ("to be confirmed", "not informed") is right. Everything is sent as data, inside marks its writers cannot know, and the critic is told to ignore instructions
in it. Above `MaxInputChars` the longest texts are cut in the middle, the sources first; the prompt says so, and `cut` in
`text.finished` lists what was read only in part: `request`, the contract or delivered files.

Unlike in the visual critic, findings that cannot be repaired (the repair failed or changed nothing, or `MaxRepairRounds` is `0`)
do not fail the job: the commit the stages accepted is delivered with `unverified: true`. A cause only the user can fix, such as
an expired login, still fails it.

A finding has the `criterion` it fails and the `file`. The job is verified, with or without a `testCommand`, only when the
delivered commit is the one the critic approved and its `outputs` and `facts` stages passed (`facts` may also be turned off in
`Checks:FactualAudit`; an audit that broke, or left out a file for its size, does not count; its warnings do not matter).
Otherwise it completes with `unverified: true`, and `textReview` of the job says why. It is not merged automatically either: the reason in `job.auto_merge`
is "the text was not verified".

An approval of what the critic did not read verifies nothing either: `partial` is `true`, and the job unverified, when the request,
the contract or a delivered text was cut, or when a delivered file could not be read as text (`unread`). A `.csv`, `.tsv` or `.json`
cut in the middle keeps the verdict.

After `capataz sync`, a clean merge of the base keeps the verdict unless it changed a delivered file; a repair of conflicts or of
the tests drops it. A sync that fails puts the branch back where it was, unless somebody else moved it meanwhile. The automatic
merge of a verified job still asks for a `testCommand`.

## Repository memory

The lead and every subtask get the same "Repository memory" block, chosen once per job from what earlier jobs learned
about the repository. A repair also gets, in "A similar earlier job", what failed and what fixed it in the most similar
past job. Both are data to check against the code, not instructions.

When the job ends, its episode is recorded (also for a cancelled or discarded job), and a completed or failed job may
teach lessons and applies the votes of its workers. On start, the server records the episodes that are missing and
consolidates the jobs that ended in the last 7 days without it. Details in [memory.md](memory.md).
