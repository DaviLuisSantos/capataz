# M1 acceptance — 2026-11-24

Windows 10 Pro 19045, .NET SDK 10.0.404, codex-cli 0.169.0, git 2.51.0.

## 1. `dotnet test`

30/30 passed (three consecutive runs, ~13 s each).

## 2. Real Codex task

Test repository recreated from M0 commit `6ce0756` (`Slug.From` throws `NotImplementedException`,
4 xUnit tests); `dotnet test` there: 4 failed. Task: `worker=codex`, `testCommand="dotnet test"`,
`timeoutSeconds=900`; the prompt asked Codex to implement `Slug.From`, not touch the tests and not run them.

Durable events received over SSE (`curl -N .../events`), plus 22 `worker.output` and 9 `verify.output`:

| seq | event | key payload |
|---|---|---|
| 1 | task.created | baseCommit `2effb51` |
| 2 | worktree.created | branch `capataz/01a20e98317378229846844e33d5f288` |
| 3 | worker.started | codex |
| 4 | worker.finished | exit 0, 120.9 s, tokens in 187,271 (171,264 cached) / out 1,648 (281 reasoning) |
| 5 | changes.committed | `40019cc`, files `src/Slugs/Slug.cs` |
| 6 | verify.started | `dotnet test` @ `40019cc` |
| 7 | verify.finished | passed, exit 0, 26.4 s, "Passed! - Failed: 0, Passed: 4" |
| 8 | task.completed | approved |

Final state: `status=approved`, `summary="verified and approved"`. Diff: only `src/Slugs/Slug.cs`
(+31/−1). Codex ran 6 read-only shell commands and did not run the tests. Task and verify worktrees
were removed; the branch was kept; the main checkout stayed clean.

Codex stderr showed 2 × `CreateProcessWithLogonW failed: 267` and 1 × "patch rejected: writing outside
of the project" before it recovered. Cause: the server was launched from inside the Claude desktop app
(MSIX), so `%LOCALAPPDATA%` was redirected to `Packages\Claude_…\LocalCache`.

**Fixed after acceptance (same day):** reproduced without model quota with
`codex sandbox -P :workspace -C <dir> cmd /c cd`: the redirected path fails with error 267 and the real
path succeeds. Capataz now resolves the data directory, the repository root and the worker's working
directory to their real path. Checked live from inside the Claude app: the fake task's worktree is
recorded under `Packages\Claude_…\LocalCache\Local\Capataz\worktrees`, and `codex sandbox` runs there
(exit 0).

**Confirmation run with Codex (same day, same prompt and repo, server again launched from inside the
Claude app):** `approved`, 8 durable events, **no stderr at all** (no error 267, no rejected patch), Codex ran
2 commands (both read-only, exit 0) plus one file change. Worker 37.7 s, tokens in 78,505 (57,600 cached) /
out 839 (213 reasoning); verification 4/4 in 8.3 s; 47 s in total (versus 151 s before the fix). Diff:
`src/Slugs/Slug.cs` only (+35/−1). Server RAM: 83.7 MB idle, 112.1 MB peak; tree 566 MB sampled.

## 3. Server RAM

| Moment | Server working set (peak) |
|---|---|
| Idle, 20 s after start | 80.9 MB (private 34.7 MB) |
| During the Codex task (151 s) | 114.3 MB (`PeakWorkingSet64`, exact) |
| Whole tree during the task (server + codex + dotnet test) | 561.9 MB sampled, 18 processes max |

The tree figure is sampled (~1.2 s interval via `Win32_Process`), so short peaks may be missed.
A dry run with the fake worker and `dotnet test` (rejected, as expected) peaked at 107.6 MB.
