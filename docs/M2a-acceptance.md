# M2a acceptance — 2026-11-24

Windows 10 Pro 19045, .NET SDK 10.0.404, Claude Code 2.1.331 (lead, `claude auth status`: login by
`claude.ai` subscription, Max; `ANTHROPIC_API_KEY` is removed from the child environment), DSH through
`dsh.cmd` (DeepSeek Harness), git 2.51.0. Server built in Release, started with
`--Capataz:Dsh:Executable=<dsh.cmd> --Capataz:Lead:Lean=<false|true> --Capataz:DataDirectory=<scratch>`.

Budget: 3 real lead calls and 1 real job (the third call is the job). All three were used, none retried.

## 1. `dotnet test`

101/101 passed (`dotnet test Capataz.sln`, Debug, ~15 s). The M1 tests are among them unchanged.

## 2. Real planning (`planOnly`, call 1 and 2)

Test repository `%TEMP%\capataz-m0\repo`: clean, `main` at `6ce0756` (not touched; only `capataz/job-*`
branches were added). Request: *add Slug.Truncate(string, int) with tests and document both methods in the
README*. `allowedWorkers=["dsh","codex"]`, `buildCommand="dotnet build"`, `testCommand="dotnet test"`.

| | Call 1: `Lean=false` | Call 2: `Lean=true` (`--safe-mode`) |
|---|---|---|
| Plan | 1 subtask (`truncate`: code + tests + README), worker `dsh` | 2 independent subtasks (`truncate`, `readme`), both `dsh` |
| Cost (`total_cost_usd`) | **US$ 0.4106** | **US$ 0.1621** |
| Lead time (`duration_ms`) | 29.2 s | 27.0 s |
| Job `planOnly` total | 38.2 s | 29.4 s |
| Tokens in (cached / cache write) | 129,964 (84,551 / 45,407) | 69,947 (56,300 / 13,641) |
| Tokens out | 1,518 | 2,084 |
| Model | `claude-opus-5-5` | `claude-opus-5-5` |
| Peak RAM, tree (server + `claude.exe` + `ai-memory.exe` MCP child) | 458 MB (server peak 104 MB) | see section 3 |

`--safe-mode` worked (no auth failure): 61% cheaper and slightly faster. The default plan also had to start the
user's MCP servers (`ai-memory.exe` showed up in the process tree). The lean plan split the work into two
parallel subtasks and each one was precise; the non-lean plan used one. **Lean was chosen for the real job.**
The plan validator reported no added dependency and neither answer needed a second attempt.

The `--json-schema` argument (a JSON string full of quotes) reached `claude` intact: `claude` resolves to
`claude.exe`, not a `.cmd` shim, so the quoting concern from T3 did not apply here (it would still apply to a
`claude.cmd`; not tested). `structured_output` was present in the answer and was the path used.

## 3. Real job (call 3, `Lean=true`)

Job `01a20ec486327f518999000702e8e7c6`, `planOnly=false`. **Status `completed`, 55.4 s** (server clock;
60 s wall including polling), no subtask failed, no retry.

Durable events received over SSE (`curl -N .../events`), plus 77 `worker.output` and 22 `verify.output` live frames:

| event | count | notes |
|---|---|---|
| job.created, plan.requested, plan.created | 1 each | plan 26 s after creation (lead 24.5 s) |
| subtask.scheduled, task.created, worktree.created | 2 each | both subtasks started within 2 ms of each other |
| worker.started / worker.finished | 2 each | exit 0, no timeout |
| changes.committed | 2 each | |
| verify.started / verify.finished | 2 each | `dotnet build`, passed, exit 0 |
| task.completed | 2 | `approved=true, verified=true` |
| job.completed | 1 | `completedSubtasks=[truncate-impl, readme]` |

Final state (`GET /jobs/{id}`): `status=completed`, `addedDependencies=[]`, 1 plan attempt.

| Subtask | Worker | Branch | Commit | Files | Tokens in (cached) / out | Cost (est.) | Worker time | Build |
|---|---|---|---|---|---|---|---|---|
| `truncate-impl` | dsh | `capataz/job-02e8e7c6/truncate-impl` | `f0e4231` | `src/Slugs/Slug.cs` (+20), `tests/Slugs.Tests/SlugTests.cs` (+21) | 36,190 (32,640) / 1,998 | US$ 0.00183 | 17.7 s | passed in 5.7 s |
| `readme` | dsh | `capataz/job-02e8e7c6/readme` | `380a9ee` | `README.md` (+85) | 70,691 (66,176) / 2,676 | US$ 0.00248 | 24.0 s | passed in 4.1 s |

Branches in the test repo: `git branch --list "capataz/job-*"` shows exactly those two; `main` stayed at
`6ce0756` and the working tree stayed clean. The task and verify worktrees were removed.

| Total | |
|---|---|
| Tokens (lead + workers) | 176,820 in (157,138 cached, 11,611 cache write) / 6,583 out |
| Cost | lead US$ 0.1428 + workers US$ 0.0043 = **US$ 0.1471** |
| Time | 55.4 s: plan 26 s, workers in parallel ~24 s, build ~4 s |
| Plan | 2 subtasks, no dependency (distinct files) |

All three real calls together cost US$ 0.72 (lead) + US$ 0.004 (DSH estimate). The DSH cost is estimated
from the configured price table (off-peak at 18:15 UTC on a Tuesday); no DeepSeek invoice was consulted.
The DeepSeek credential was present (no `MISSING_CREDENTIAL`). DSH's stderr only had the line
`model listing ... loaded 2 model(s)` for each run.

### RAM

Sampled every ~750 ms through `Win32_Process` over the whole server tree.

| Moment | Working set |
|---|---|
| Server idle (first samples) | 79.4 MB |
| Server peak (`PeakWorkingSet64`, exact), whole session of call 2 + job | 121.6 MB |
| Whole tree peak, session with calls 2 and 3 (server, `claude.exe`, 2 × DeepSeek Harness, `cmd`, `conhost`, 12 processes) | **799 MB** |
| Whole tree peak, session with call 1 (server + `claude.exe` + `ai-memory.exe`) | 458 MB |

The 799 MB figure is the maximum of the second server session, which also contained the call 2 plan; the job
alone was not isolated, but the peak is expected during the two parallel DSH workers (12 processes). It is a
sample, so shorter peaks can be missed.

## 4. Findings

- **DSH `final` line (parser was inferred).** The real line is
  `{"type":"final","sessionId":...,"reason":{"kind":"completed"},"text":"..."}`: `reason` is an object (`kind`)
  and there is no `status`/`completed` field. `DshRunAccumulator` reads `reason` as a string, so
  `FinalReason` is null on real runs; `Completed` is still true only because a missing `status` is treated as
  completed. Nothing depends on either property today (the worker result comes from the exit code, the last
  `text` frame and `step_end` usage, all of which matched the real log). **Pending fix** (not in T7's file
  list): read `reason.kind`, and use `Completed = kind == "completed"` so an error kind is not reported as
  completed.
- Lean planning is 2.5x cheaper than the default and had the same quality here; make it the default
  (`Capataz:Lead:Lean=true`) after one more sample, since one request is not a benchmark.
- The subtask verification runs `buildCommand`; `testCommand` is stored on the job but only M2b runs it, so the
  two branches were not merged or tested together.
