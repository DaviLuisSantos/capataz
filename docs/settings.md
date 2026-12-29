# Settings

Server settings table and data directory layout, moved from the README.

The server listens on `http://127.0.0.1:5317` only (loopback, whatever `--urls` says), unless remote mode is on
(see "Remote access" in [api.md](api.md)).
Settings (`appsettings.json`, environment `Capataz__X`, or `--Capataz:X=...`):

| Setting | Default | Meaning |
|---|---|---|
| `Capataz:Port` | `5317` | Loopback port |
| `Capataz:Remote:Listen` | off | Extra address for other machines, e.g. `0.0.0.0:5317`, `[::]:5317` or the address of one interface; requests not from loopback then need the access token (see "Remote access") |
| `Capataz:Fleet:Receive` | `false` | This is the central installation: it takes the usage data of the others (see "Several installations" in [telemetry.md](telemetry.md)) |
| `Capataz:Fleet:Hub`, `Token` | off | Address of the central installation and its token (`capataz remote fleet-token` there); with both set, usage data is sent |
| `Capataz:Fleet:Name`, `IntervalSeconds` | name of the computer, `60` | Name shown on the central installation, and seconds between two sendings |
| `Capataz:MaxConcurrency` | `6` | Tasks running at once; with `AutoConcurrency` on, this is the ceiling of a limit that follows the free RAM (a DSH worker uses ~1.3 GB, a Codex run ~1 GB) |
| `Capataz:MaxConcurrentVerifications` | `3` | Build/test verifications at once across tasks, repairs and integration (`0` = no limit); waiting for a slot does not count against the timeout |
| `Capataz:AutoConcurrency` | `true` | Limit `MaxConcurrency` to `(free RAM - ConcurrencyReserveMb) / ConcurrencyPerWorkerMb` (minimum 1; minimum 2, up to `MaxConcurrency`, while free RAM is at least `ConcurrencyReserveMb`), recalculated every `ConcurrencyRecheckSeconds` with the RAM of the active workers counted as available; lowering the limit does not interrupt running tasks, it only makes new ones wait |
| `Capataz:ConcurrencyRecheckSeconds` | `30` | Seconds between recalculations of the auto limit (`0` = only at startup) |
| `Capataz:ConcurrencyReserveMb` | `2048` | RAM kept free for the system by the auto limit |
| `Capataz:ConcurrencyPerWorkerMb` | `768` | RAM assumed per concurrent worker by the auto limit |
| `Capataz:DataDirectory` | `%LOCALAPPDATA%\Capataz` / `~/.local/share/capataz` | Database, logs, worktrees |
| `Capataz:CodexExecutable` | `codex` | Resolved through `PATH`/`PATHEXT` (`codex.cmd` on Windows) |
| `Capataz:EnableFakeWorker` | `false` | Registers the in-process `fake` worker |
| `Capataz:ReuseQuestionWorktree` | `true` | Questions reuse one worktree per repository (see "Question mode") |
| `Capataz:ContextMaxChars` | `60000` | Size limit of the earlier conversation sent with a continuation (see "Conversation context") |
| `Capataz:DirectAnswer` | `true` | Answer questions in the repository folder when the worker allows it (see "Direct answer") |
| `Capataz:Workers` | built-in | Worker catalog (see "Workers") |
| `Capataz:TestGuard` | `true` | Protects verification from tampered tests: existing tests a worker modified or deleted are restored from the base commit before the build/tests run, and added `skip`s or removed asserts are flagged (`tests.guarded` event). A request can name the tests it changes on purpose with `testsMayChange` |
| `Capataz:ProtectedFiles:Ci` | `true` | A diff that changes CI configuration (`.github/workflows/**`, `.gitlab-ci.yml`, `.gitlab-ci/**`, `azure-pipelines*.yml`, `.circleci/**`, `Jenkinsfile`) is flagged like a tampered test (`ci-changed` in `tests.guarded`; the subtask fails, the integration or repair attempt goes to repair, a race contestant is out with status `tampered`), unless the request mentions CI, workflows or pipelines |
| `Capataz:ProtectedFiles:Lockfiles` | `true` | Same for a lockfile (`package-lock.json`, `pnpm-lock.yaml`, `yarn.lock`, `packages.lock.json`, `poetry.lock`, `Cargo.lock`, `go.sum`) changed when no manifest of its ecosystem (`package.json`, `*.csproj`/`Directory.Packages.props`, `pyproject.toml`, `Cargo.toml`, `go.mod`...) changed in the same diff (`lockfile-orphan`). Lockfiles written by the lockfile sync are never flagged |
| `Capataz:ValidateCommands` | `true` | Before the lead runs, checks that the first program of the job's test and build commands can be found (on `PATH`/`PATHEXT` or in the repository root; shell builtins, variables and paths are not judged). If not, the job fails at once with failure kind `test_command_not_found`. Nothing is executed |
| `Capataz:VerifyEachWave` | `false` | After each wave of the plan (subtasks at the same dependency depth) that has `verifyAlone: false` subtasks, merges their branches on the base in a throwaway worktree and runs the build command (the test command without one) once; the next wave waits for it. A failure stops the job with failure kind `wave_verify_failed`; a merge conflict skips the check (the integration resolves it). The last wave is left to the integration. Event: `wave.verified`. Not used in races or questions |
| `Capataz:InterruptGraceSeconds` | `5` | On cancel or timeout a process is interrupted (Ctrl+C / SIGINT) and given this long to exit by itself before its tree is killed (`0` = kill at once) |
| `Capataz:CircuitBreaker:QuotaExhaustedMaxSeconds` | `18000` | Upper bound of the circuit opening after a quota exhaustion (the cooldown is the reset time the provider reported, never longer than this) |
| `Capataz:CircuitBreaker:QuotaKnownResetMaxSeconds` | `691200` (8 days) | Upper bound of the circuit opening when the reset time is explicit (`resetsAt`, `retryAfter`, "Resets in 114h59m"); `QuotaExhaustedMaxSeconds` applies only when the reset is unknown |
| `Capataz:Budget:SubscriptionWindowThreshold` | `0.95` | Fraction of a subscription window (5 h / weekly) above which the budget guard stops routing to that worker |
| `Capataz:Budget:QuotaWeights` | `off` | `fitted`: a Claude run in flight holds the share of the 5 h and 7 d windows its tokens are expected to use (see "Quota weights by token kind"); the budget guard and the router's paced quota count it |
| `Capataz:Budget:QuotaWeightsMinSamples` | `20` | Usable samples (Claude calls with a quota delta and no concurrent call) below which the token weights are not fitted |
| `Capataz:Golden:AlertDropPoints` | `10` | Approval drop, in percentage points against the previous run, from which `capataz golden report` warns and exits 1 |

Data directory layout: `capataz.db` (event log), `logs/{taskId}.jsonl` (raw worker stdout),
`logs/{taskId}.stderr.log`, `worktrees/{taskId}` and `verify/{taskId}` (both removed when the task ends), and
`qworktrees/{hash}` (the shared question worktree of each repository, kept between runs).
