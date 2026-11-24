# M3 acceptance — 2026-11-24

Windows 10 Pro 19045, .NET SDK 10, Claude Code 2.1.331, codex-cli 0.169.0, DSH 0.2.2-rc.5 (`dsh.cmd`), git 2.51.0.

## 1. `dotnet build Capataz.sln && dotnet test Capataz.sln`

0 errors. 241 passed, 3 skipped (the real-CLI tests, which need `CAPATAZ_REAL=1`), 0 failed. Two earlier full
runs each lost one flow test to its timeout while other processes were loading the machine; the same tests pass
alone and on the next full run (2 min 14 s), so they are load-sensitive, not broken.

## 2. Real run (budget: 1 lead call, 1 job)

`CAPATAZ_REAL=1 CAPATAZ_DSH=<dsh.cmd>`, happy path with real lead and real DSH workers on the M0 test repo:
`Completed` in 51 s, estimated cost **US$ 0.2392** (lead 0.2372, workers 0.0021, repair 0, escalation 0).
Peak RAM of the test process tree: **710 MB** (the sampler now counts only the process and its descendants).

## 3. Single binary

`dotnet publish src/Capataz.Server -c Release -r win-x64` gives `capataz.exe`, a self-contained single file of
**112,116,419 bytes** (about 107 MiB) plus 8 other files in the output folder. `dotnet build -r linux-x64` compiles.
Smoke test of the published exe on a free port with a temporary data directory:

- `capataz serve`: `GET /health` returned `{"status":"ok",...,"workingSetBytes":92213248}` (about 88 MB idle).
- `GET /` returns 200 `text/html` (UI embedded in the exe); a request with `Host: evil.com` returns 421.
- `GET /budget` returns the month's budget status; `capataz budget` (with `CAPATAZ_URL`) prints it.
- `POST /admin/stop` returns 202 and the process exits.
- `capataz doctor`: git, codex and claude ok; dsh is found through `Capataz:Dsh:Executable`, `CAPATAZ_DSH` or `PATH`.

## 4. Not exercised for real

- The budget guard (swap on overspend, refusal, Claude-call limits, `--force-claude`) is covered by tests with
  the fake workers (`BudgetGuardTests`, `BudgetFlowTests`) only. The rung 1 swap and the rung 2 Claude check in
  `RepairEngine` have no direct test.
- The Web UI was checked for syntax (`node --check`) and for being served, not driven in a browser.
- The Linux build was not run.
- Windows MSIX/`LocalCache` behavior of `--include-uncommitted` and of the background `serve` launch was not tested.

## 5. Fixes found on the way

- A subtask that finished without changing a file was labelled `build_failed`; it is now `no_changes`
  (`RepairKind.SubtaskNoChanges`), and a real build failure keeps `build_failed`.
- `MemorySampler` summed processes by name; it now sums the test process and its descendants only.
