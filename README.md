<p align="center">
  <img src="docs/brand/capataz-icone.svg" width="128" alt="Capataz icon: a foreman in a wide-brimmed hat, one eye on the job">
</p>

<h1 align="center">Capataz</h1>

<p align="center"><b>The foreman for your coding agents.</b><br>
You say what you want done. It hands out the work, keeps an eye on the crew and checks what comes back.</p>

<p align="center"><a href="https://capataz.daviluis.dev/en/"><b>See it work</b></a> | <a href="README.pt-BR.md">Português (Brasil)</a></p>

*Capataz* is Portuguese for foreman, and that is the job: it runs on your machine, between you and the agents you already
use, and gives you back a change on a branch of its own, ready to review and merge.

1. **You ask** in plain language. A router decides whether the request only reads the repository or changes it, which worker
   runs it and whether it needs a plan.
2. **The crew works apart.** Each worker edits in an isolated git worktree; your checkout is not touched.
3. **The foreman checks.** Workers only edit. Capataz runs your tests itself, in a **separate clean worktree** and with a
   timeout, and sends what fails back for repair. Without a test command, the job says it was not verified.
4. **You decide.** You get an answer, or an integration branch and its diff, in the Web UI, the CLI, the Windows desktop app
   or the HTTP API.

While a job runs, you stay in charge:

- **Silent worker.** After 90 seconds without output the screen says so; at the limit (10 minutes by default) the partial
  work is kept and another worker goes on.
- **Worker questions.** A worker may ask you something, on any screen: a card in the Web UI, `capataz reply <jobId>
  "<answer>"` or `/reply` in the chat.
- **Redo with another.** `capataz retry <jobId> <subtaskId> [--worker] [--model] [--effort] [--from-scratch]`, `/retry` in
  the chat, or "Redo with…" on the agent map (`POST /jobs/{id}/subtasks/{subtaskId}/retry`).
- **Unfixed findings.** If a delivery ends with blocking review findings nobody fixed, the final card warns and offers
  "Fix" before merging.

![A delivered request in the Web UI: plan, subtasks, merge of the branches, tests and the branch ready to merge](docs/ui/sessao-en.png)

**Windows:** download and run the `setup.exe` from the [releases page](https://github.com/DaviLuisSantos/capataz/releases) (Linux: see Install). Then:

```powershell
capataz doctor                                                                                # check providers and git
capataz run "add a --version flag"                                                            # run your first request
```

## Why Capataz

Agents write the code. Choosing which one does it, checking who still has quota, splitting the work, keeping the copies
apart, joining the branches, running the tests and sending back what failed was left to you. **You became the foreman of your
agents**, and each new one is one more to look after. Capataz takes that job: you say what you want and decide if it goes in.

**Why more than one model?** Three reasons, and all three came from using it:

- **Thinking is expensive, typing is cheap.** Planning takes a strong model; writing what is already well planned does not.
  In one large task Claude planned (US$ 1.13) and DeepSeek wrote all 16 parts (US$ 0.14): US$ 1.27, against US$ 3.53 for
  Claude Code alone. It was one run on each side, and Capataz took 14 minutes against 10
  ([report, in Portuguese](docs/M5-dsh/relatorio.md)).
- **The author is a poor judge.** Of 15 deliveries that passed the tests, a review by hand found 10 right, 4 incomplete and
  1 wrong ([sample](https://github.com/DaviLuisSantos/capataz/issues/21)). So a second model compares the change with the
  request, on by default. [Researchers measured the same bias](https://arxiv.org/abs/2603.04582) in models that judge their
  own work.
- **A quota runs out, the work does not.** A subscription close to its limit is left out until it renews, and the work goes
  to a worker that still has quota.

**Where it fits.** "Orchestration" means different things in different tools. These are layers, and you can use more than one:

| Layer | What it does | You say |
|---|---|---|
| **Capataz** | Takes the request, chooses who does it, checks and delivers | what you want done |
| Workspace (Orca, Alethe) | Opens several agents side by side and organizes the sessions | who to open and what each one does |
| Agent, or harness (Claude Code, Codex, DeepSeek Harness) | Gives the model hands: reads files, edits, runs commands | the task, and you follow along |
| Model (Claude, GPT, Gemini, DeepSeek) | Reads and writes text | one question at a time |

Orca and Alethe can also orchestrate, with one agent leading the others. In Capataz that is not a mode to turn on: every
request goes through it, and the program runs the tests, not an agent.

**When it is not worth it.** For a change of a few lines, ask your agent directly. If you are in a hurry, know that in the
four tasks we measured it cost half as much and took twice as long. And without tests it delivers, but the checking is yours
again.

## Alternatives

Other projects with a similar aim, as their own pages describe them (December 2026). Pick by what you want to hand over:

| Project | What it does | Where it differs from Capataz |
|---|---|---|
| [orch](https://github.com/Howard2000/multi-agent-orchestrator) | Claude plans, Codex codes in its own worktree; orch runs build and tests and feeds errors back; a human merges | The closest. One fixed pair (Claude and Codex), no choice of worker by cost or quota |
| [AIWorks](https://github.com/netbka/aiworks) | Windows supervisor: Claude Code, Codex and Cursor follow an approved plan in worktrees, a separate session checks each step, delivers pull requests | An agent checks the work, not a test run by the program. Early preview |
| [ccswarm](https://github.com/nwiizo/ccswarm) | Plan, review by a quorum of agents, implement, review, fix | Bets on review by several agents; runs on Herdr |
| [Agent Orchestrator](https://github.com/ComposioHQ/agent-orchestrator) | Plans and supervises fleets of agents from task to merged pull request; desktop, mobile and cloud workers | Built around the pull request and CI, not a local check |
| [Regente](https://regente.dev) | Joins the agents you already opened and blocks two of them from editing the same file before merge | Does not start, plan or test: it coordinates. All agents share one checkout instead of worktrees |
| Claude Agent Teams | A lead Claude with teammate Claudes | Claude only |

Workspaces such as [Orca](https://github.com/stablyai/orca), Conductor and T3 Code open agents side by side in worktrees;
the checking stays with you. A longer list:
[awesome-multi-agent-orchestrators](https://github.com/Agent-Analytics/awesome-multi-agent-orchestrators).

What Capataz does that these mostly do not: the program, not an agent, runs your tests in a clean worktree; the worker is
chosen by cost and remaining quota across many providers; a second model reviews by default; and it runs on Windows as an
installer, a service and a desktop app.

## The crew

Use the agents you already have, alone or together:

| Worker | Runs through |
|---|---|
| Claude | Claude Code CLI (`claude`) |
| Codex | Codex CLI (`codex`) |
| DeepSeek | `dsh` CLI |
| Claude, billed per use | Anthropic API, with its own key and spend limit |
| Gemini | Gemini API |
| GitHub Copilot | Copilot CLI (`copilot`) |
| OpenCode | `opencode` CLI, with OpenRouter models |
| Free models over HTTP (`free-http`) | OpenRouter and OpenAI-compatible APIs, without a CLI |
| Antigravity | `agy` CLI, one worker per configured profile |
| Your own | Any agent that speaks the Agent Client Protocol (ACP), or any command, added in the settings |

Some workers are off until you enable them ([docs/config.md](docs/config.md)). OpenRouter can also plan the jobs, and Ollama
can handle small supporting steps such as routing. Other AI clients can drive Capataz through its MCP server (`capataz mcp`).
In Claude Code, the plugin sets it up together with a delegation skill ([`plugins/capataz`](plugins/capataz/README.md)):
`/plugin marketplace add DaviLuisSantos/capataz`, then `/plugin install capataz@capataz`. In Codex:
`codex plugin marketplace add DaviLuisSantos/capataz`, then `codex plugin add capataz@capataz`. In Gemini CLI:
`gemini extensions install https://github.com/DaviLuisSantos/capataz` (Gemini turns MCP servers off in a folder you have not
marked as trusted). In Antigravity:
`agy plugin install https://github.com/DaviLuisSantos/capataz/tree/main/plugins/capataz-antigravity`.

Plan, status and backlog (in Portuguese): [`docs/PLANO.md`](docs/PLANO.md).

## Install (0.1.0-beta.4)

Packages for the **0.1.0-beta.4** beta release are on the [releases page](https://github.com/DaviLuisSantos/capataz/releases), for x64 only. They need no
.NET installed, only git and one provider (below).

| Platform | Package | What it has |
|---|---|---|
| Windows | `capataz-<version>-win-x64-setup.exe` | Installer with the same files as the zip, plus `PATH`, Start menu shortcut and "Installed apps" entry |
| Windows | `capataz-<version>-win-x64.zip` | CLI, server and Web UI (`capataz.exe`), desktop app (`capataz-desktop.exe`), updater |
| Linux | `capataz-<version>-linux-x64.tar.gz` | CLI, server and Web UI (`capataz`), `install.sh`. No desktop app |
| Claude Desktop | `capataz-<version>.mcpb` | Extension that connects Claude Desktop to the installed Capataz: open the file to install it ([`plugins/mcpb`](plugins/mcpb)) |

**Windows.** Run the `setup.exe`: it installs into `%LOCALAPPDATA%\Programs\Capataz` (no administrator needed) and sets up the
`PATH`, the shortcut and the "Installed apps" entry, the same as the one-line install. `capataz update` and `capataz uninstall`
work on it as usual. For a silent install: `capataz-<version>-win-x64-setup.exe /VERYSILENT /DIR=<folder>`.

**winget.** From the first final (non-beta) release on, the setup.exe is also available through winget (not published yet):

```powershell
winget install DaviLuisSantos.Capataz
```

It installs the same way as the `setup.exe` (same registry key, same folder), so you can update with `winget upgrade` or with
`capataz update`, whichever you prefer. Removing it with `winget uninstall` keeps your data (jobs, settings, logs).

**Zip.** Without the installer, extract the zip into `%LOCALAPPDATA%\Programs\Capataz`, then in that folder:

```powershell
.\capataz.exe doctor
.\capataz.exe serve
```

**Linux.** Extract the package into a folder of its own and run the installer in it. It copies the files to
`~/.local/opt/capataz` and links `~/.local/bin/capataz` (`sh install.sh --help` lists the options):

```sh
mkdir capataz-pkg && tar -xzf capataz-*-linux-x64.tar.gz -C capataz-pkg
sh capataz-pkg/install.sh
capataz doctor
capataz serve
```

Then open `http://127.0.0.1:5317`.

**One provider is required** to plan and change code: the `claude` or the `codex` CLI on `PATH` and logged in, or an API
key in `GEMINI_API_KEY` or `OPENROUTER_API_KEY`. Ollama alone is not enough, since it cannot be the lead. Capataz picks
the one this machine has (see [docs/config.md](docs/config.md)); with none, the server still starts, and `capataz doctor`
and the startup log say what to install.

### One-line install (alternative)

The `setup.exe` above is the main way to install on Windows. This script does the same from PowerShell:

```powershell
# Windows (PowerShell)
irm https://raw.githubusercontent.com/DaviLuisSantos/capataz/main/scripts/install.ps1 | iex
```

```sh
# Linux
curl -fsSL https://raw.githubusercontent.com/DaviLuisSantos/capataz/main/scripts/install.sh | sh
```

The installer picks the newest release of the `beta` channel (set `CAPATAZ_CHANNEL=stable` for final releases only),
checks the SHA-256 of the package and installs it. On Windows it also adds the folder to
the user `PATH`, a Start menu shortcut and an entry in "Installed apps". It needs a release from 0.1.0-beta.2 on, the
first one published with `release.json`.

**Update.** `capataz update` downloads the newest release of your channel, checks its SHA-256, replaces the files and
restarts the server. The previous version is kept in `previous\` and the database is backed up before any migration.

```sh
capataz update --check            # only say whether there is a newer version
capataz update                    # update (waits for running jobs unless --force)
capataz update --channel stable   # channel for this run: stable (final releases) or beta (all, the default)
capataz update --version 0.1.0-beta.3   # pin a version
capataz update --status           # progress of an update in the background
```

Other flags: `--now` (do not wait for the idle server: running jobs are interrupted and can be resumed), `--wait` (stay until it finishes), `--force`. The channel is also
the `Update:Channel` setting, and the server checks for a new version every 12 h unless `Update:Check` is `false`
([docs/config.md](docs/config.md)); it only tells you (in `capataz status` and the Web UI), it never applies by itself.
From a source checkout on Windows, `scripts/Update-Capataz.ps1 -FromRelease` just calls `capataz update --wait`.

**Rollback.** `capataz update --rollback` puts back the version in `previous\` and restores the database backup made
before the update.

**Uninstall.** `capataz uninstall` removes the files, the `PATH` entry, the shortcut, the autostart entry and the
"Installed apps" entry. Your data (jobs, settings, logs) is kept with `--keep-data`; add `--yes` to skip the question.
Without `--keep-data` the data directory is deleted too.

## Run from source

Requirements: .NET 10 SDK, git, and on `PATH` the CLIs you use: `dsh` (with its API key), `codex` and `claude`
(logged in).

```powershell
dotnet test
dotnet run --project src/Capataz.Server -c Release -- serve
```

`dotnet test` runs the fast tests (about a minute). End-to-end variations are marked `[Trait("Category", "Slow")]` and stay out of
it; the release runs everything with `dotnet test tests/Capataz.Tests -p:AllTests=true`. An explicit `--filter` includes the slow ones it matches.

The server project is the same binary as the CLI, so running it from source needs the `serve` argument: without
arguments in a terminal it opens the interactive CLI session instead (see "Conversation UI" in [docs/cli-ui-budget.md](docs/cli-ui-budget.md)).

Settings, the data directory layout and the rest of the reference are in [docs/settings.md](docs/settings.md).

## Documentation

The rest of this document moved to `docs/`, by subject:

- [Configuration layers and provider detection](docs/config.md)
- [Settings table and data directory](docs/settings.md)
- [Remote access, HTTP API, SSE and event model](docs/api.md)
- [Remote sessions: dropped connections, restarts and two devices](docs/remote-sessions.md)
- [Delivery kinds: videos, documents, text and data, `capataz new`](docs/kinds.md)
- [Jobs: lead, subtasks, integration, verification and repair (M2a, M2b)](docs/jobs.md)
- [CLI, Web UI, budget, workspaces, router and question mode (M3)](docs/cli-ui-budget.md)
- [Worker catalog, routes, advisor and direct answer (M6)](docs/workers-routes-advisor.md)
- [Repository memory](docs/memory.md)
- [Scheduled backups and offline restore](docs/backup.md) (in Portuguese)
- [Telemetry](docs/telemetry.md)
- [Orchestration details: cited issues, guard, desktop app, layout, race, isolation, duel](docs/orchestration.md)
- [Antigravity, pools, provider order and OpenRouter / OpenCode](docs/orchestration-additions.md)
- [Architecture](docs/architecture.md)
- [Glossary](docs/glossary.md) ([em português](docs/glossario.md))
- [Interface languages](docs/i18n.md)
- [Brand: icon and colours](docs/brand/README.md) (in Portuguese). In the app the icon follows the theme, or stays in the brand colours if you prefer


## Linux

Checked on 10/12/2026 on Ubuntu 26.04 (WSL2), .NET SDK 10.0.405, Node.js 26.15.0: `dotnet test tests/Capataz.Tests`
passes (2200 passed, 9 skipped, 0 failed), and a real job (`capataz run ... --change --skip-plan --workers codex --test
"python3 test_calc.py"`, codex CLI for Linux) ended approved with the integration verified (US$ 0.05, 14 s).

- Build: `dotnet publish src/Capataz.Server -c Release -r linux-x64` gives a single `capataz` binary (~106 MiB).
- The `capataz` binary does not need the ICU library. The .NET SDK does, to build from source: without it (minimal images,
  WSL Ubuntu without `libicu`), install `libicu` or set `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`. A console without a
  UTF-8 locale also breaks the `dotnet` CLI: set `LANG=C.UTF-8`.
- The port comes from `Capataz:Port` (`Capataz__Port=5318`); `serve --urls` is ignored. The CLI finds the server through
  `CAPATAZ_URL`.
- The test suite needs `node` on `PATH`: the fake ACP agents, Copilot, the Codex app-server and the interrupt tests are
  Node scripts. Fake CLIs are `sh` scripts, made executable by the tests.
- Workers are the Linux builds of their CLIs (`npm i -g @openai/codex`, etc.), each with its own login. Under WSL a
  Windows login can be reused in place, without copying it, with a link: `ln -s /mnt/c/Users/<you>/.codex/auth.json
  ~/.codex/auth.json`.
- Under WSL, run Capataz and the repositories on the Linux file system (`~`), not on `/mnt/c`: worktrees and builds
  there are much slower, and Windows and Linux git would share one index.
- The desktop app is Windows-only; everything else (CLI, server, Web UI) is the same.
- Repository paths are compared case-insensitively on every OS (`ArmStatistics.RepoKey`), so on Linux two
  repositories whose paths differ only by case share history statistics.

## Code signing policy

Free code signing provided by [SignPath.io](https://signpath.io), certificate by [SignPath Foundation](https://signpath.org).
The Windows executables and the installer are meant to be signed this way once the SignPath Foundation approves the
project; until then the releases are not signed and Windows SmartScreen may warn about an unknown publisher. See the
[code signing policy](docs/code-signing.md) and the [privacy policy](docs/privacy.md).

## Further reading

- Article: [two agents on the same code, and when isolating the work in branches pays off](https://portfolio.daviluis.dev/en/articles/dois-agentes-no-mesmo-codigo?utm_source=github)
- [Case study](https://portfolio.daviluis.dev/en/projects/capataz?utm_source=github)

## Contributing & Security

- [Contributing guide](CONTRIBUTING.md)
- [Security policy](SECURITY.md)
- [Code of conduct](CODE_OF_CONDUCT.md)
- [Changelog](CHANGELOG.md)
- [GitHub Issues](https://github.com/DaviLuisSantos/capataz/issues)

## License

[MIT](LICENSE).

## Known limitations

- Paths handed to workers are resolved to their real location (`RealPath`, via `GetFinalPathNameByHandle`
  on Windows). This matters when the server runs inside an MSIX-packaged app (for example launched from the
  Claude desktop app): Windows silently redirects `%LOCALAPPDATA%` to the package's `LocalCache`, and
  Codex's sandbox refuses the redirected path (`CreateProcessWithLogonW failed: 267`). Junctions and
  symbolic links are resolved the same way. On Linux paths are only made absolute.
- The queue is in memory. `queued` tasks created through `/tasks` survive a restart (they are enqueued again from
  the event log), but a task that was running still becomes `task.failed` (`interrupted`). An interrupted job,
  including its queued subtasks, is not restarted automatically: resume it with `POST /jobs/{id}/resume`. The
  exception is a job that was waiting for a quota to come back: it is resumed when the server starts.
- "The worker only edits" is enforced by the prompt and by Capataz running the tests itself; Codex's
  `workspace-write` sandbox (used for changes) can still run commands.
