# M2b acceptance — 2026-11-24

Windows 10 Pro 19045, .NET SDK 10, Claude Code 2.1.331 (lead and `ClaudeWorker`, subscription login;
`ANTHROPIC_API_KEY` is removed from the child environment), DSH through `dsh.cmd`, git 2.51.0. Harness:
`tests/Capataz.Tests/RealAcceptanceTests.cs`, run with `CAPATAZ_REAL=1` and `CAPATAZ_DSH=<dsh.cmd>`. Test repo
copied from `%TEMP%\capataz-m0\repo` (the original is never touched). `Capataz:Lead:Lean` was the new default
(`true`) and no call failed authentication, so it stays `true`.

## 1. `dotnet test`

`dotnet test Capataz.sln` without `CAPATAZ_REAL`: 144 passed, 3 skipped (the real tests), 0 failed.

## 2. Real runs

| Test | Result | Cost (est.) | Time |
|---|---|---|---|
| Happy path: real lead + real DSH, `dotnet test` as job test | `completed`, integration branch and non-empty diff | **US$ 0.2447** = lead 0.2423 + workers 0.0023 | 57 s |
| Repair: fake lead, subtask breaks the build, rung 1 changes nothing, rung 2 = real `ClaudeWorker` | `completed`, rung 2 was paid | **US$ 0.0267** = escalation 0.0167 + lead 0.0100 (fake lead's configured figure, not a real call) | 14 s |
| Cancel: fake lead, real DSH subtask running | `cancelled`, all child processes dead, worktrees folder empty | DSH only (not recorded) | 17 s |

Real calls spent: 1 lead, 1 `ClaudeWorker`, 4 jobs (the plan allowed 3 jobs; the cancel test was repeated, see
section 3, with the owner's approval). The DSH cost comes from the configured price table, not an invoice.

## 3. Findings

- **The first cancel run proved nothing.** It looked for processes named `dsh`, `claude` or `codex`, saw 0, and
  passed on empty sets (DSH runs behind `cmd`/`node`). The test now snapshots the descendants of the test
  process (the server runs in-process) from the Win32 process table, **fails if none are seen**, and after the
  cancel requires every one of them to be gone. Second run: **5 descendant processes seen, all dead, worktrees
  folder empty**.
- **Peak RAM was not measured.** The harness figure (about 5.1 GB) sums every `node` process on the machine
  and says nothing about Capataz. The M2a numbers (server peak 121.6 MB) are the last valid ones.
- Not covered by a real run: a real lead plan with a job-level test failure and repair (the repair scenario
  uses a fake lead and a fake subtask worker), and a subtask repaired by a real rung-1 worker.
- Known label gap: a subtask repair triggered by "worker changed nothing" is reported with trigger
  `build_failed` instead of `no_changes` (the scheduler passes the reason as the failure output).
