# Worker catalog, routes, advisor and direct answer

Milestone M6, moved from the README. Includes "Advisor for workers".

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

GitHub Copilot CLI needs no `Command` worker: it is built in (see "GitHub Copilot worker" in [orchestration-additions.md](orchestration-additions.md)). A `Command` worker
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
