# CLI, Web UI, budget and single binary

Milestone M3, moved from the README (workspaces, interface, configuration, conversation, router, question mode).

## M3: CLI, Web UI, budget and single binary

`capataz.exe` is one self-contained file (about 107 MiB; `dotnet publish src/Capataz.Server -c Release -r win-x64`).
`capataz serve` runs the server; any other subcommand is the CLI, talking to `CAPATAZ_URL` (default
`http://127.0.0.1:5317`). `run` starts `serve` in the background when nothing answers `/health`.

**Update and restart.** `scripts/Update-Capataz.ps1` publishes `capataz.exe` and `capataz-desktop.exe` into the
installed folder (default `%LOCALAPPDATA%\Programs\Capataz`) and restarts what was running: it stops the server
(`POST /admin/stop`) and the desktop app (`--quit`), then starts the desktop app again if it was open, or
`capataz.exe serve` in the background otherwise, and waits for `/health`. If the publish fails, nothing is stopped.
With a job still running it asks first, since a restart marks the job `interrupted` (resume it with
`capataz resume <id>`). `-RestartOnly` restarts without publishing, and `-Force` skips the question. Publishing over
a running exe works because `Directory.Build.targets` renames the old one to `<name>.exe.old-<ticks>` first.

Without a checkout, `-FromRelease` installs the release package instead of publishing: it takes the newest release (or
`-Version <tag>`, or a local `-ZipPath`), checks that it contains `capataz.exe`, and only then replaces the files.

`capataz update` does the same without closing a terminal (from the checkout when there is one, else from the release
package; on Linux only from the package, with `install.sh`): it asks the running server (`POST /admin/update`, loopback
only) to launch the updater **detached**, and the desktop tray menu has "Atualizar e reiniciar". The updater is a child
of the server, not of the job that asked, so it survives the server stopping; it also publishes before stopping the
server, so a failed build leaves it running. By default it waits for the running jobs to finish and then updates (the
CLI returns at once; `--wait` follows the restart); `--now` does not wait, `--status` prints the last run. The progress
goes to `<DataDirectory>\update-status.json`, the log to `<DataDirectory>\logs\update.log`, and the checkout and install
folder used last time to `<DataDirectory>\update.json` (overridable with `--repo` and `--install-dir`).

**NuGet package ID.** For a future `dotnet tool`, the ID is `Capataz` (command `capataz`). On 2026-12-09 it was free
on NuGet.org, and so were `Capataz.Cli`, `Capataz.Tool` and `dotnet-capataz` (the fallbacks, in that order). Nothing
is published there yet.

**Release packages.** `scripts/Pack-Capataz.ps1` builds both packages into `artifacts/package`. The version is the
`<Version>` of `Directory.Build.props`; pushing the matching tag (`v<version>`) runs `.github/workflows/release.yml`,
which runs the tests and publishes them as a pre-release.

| Command | What it does |
|---|---|
| `capataz run "<request>"` | Job in the current repo. Options: `--test`, `--build`, `--workers a,b`, `--plan-only`, `--plan` (force the lead), `--skip-plan` (no lead, one subtask), `--question` (read only), `--change` (change files), `--model`, `--effort` (see "Router"), `--base`, `--worker <name>` (single task, M1 flow), `--include-uncommitted`, `--force-claude`, `--race <2|3>` (see "Race, context routing and reproduction"), `--repro` / `--no-repro`. Command line beats `.capataz.json` (`testCommand`, `buildCommand`, `workers`, the latter restricting the router's choice); with neither giving a command, the project's commands are detected. Without a test command the job ends `completed (unverified)` with a warning. Exit 0 only if the job completed (plan-only: planned), 1 on failure or cancel, 2 on usage error |
| `list`, `status [id]`, `diff <id>`, `cancel <id>` | Inspect and control jobs |
| `review <id> <correct\|wrong\|partial> [--note <text>]` | Record your check of an approved job (also `certo`, `errado`, `parcial`); see "False green" under Telemetry |
| `stats [--from --to]`, `budget` | Cost by role and worker, approval rate, routes; this month's budget |
| `stats --advisor [--from --to]` | Agreement of the rule advisor with the choices made (see "Rule advisor") |
| `stats --timing <jobId> [--json]` | Time each phase of a job took |
| `stats --trajectory [--from --to]` | How the early-escalation rule would have fired on past runs (see "Trajectory early escalation") |
| `doctor` | Checks what a narrated video needs (Python packages), git, codex, dsh and claude (version, flags, and only whether a login or key exists; for claude, `claude auth status` when the CLI has it: logged in or not, method and plan, never the account) |
| `stop` | `POST /admin/stop` |
| `restart [--wait\|--now]` | `POST /config/apply`, so the server reads the edited config; follows `/health` and prints the new pid. `--wait` (default) waits for the running jobs, `--now` does not. Starts the server when none is running |
| `update [--repo <path>] [--install-dir <path>] [--now] [--wait] [--status]` | Publishes this checkout (Windows), or without one installs the newest release package, and restarts (see "Update and restart"). Without a server it runs the updater directly |
| `desktop [--job <id>] [--hotkey <keys>] [--tray]` | Opens the desktop app (Windows; see "Desktop app") |

`--include-uncommitted` snapshots tracked and untracked (not ignored) files into a temporary commit built with a
temporary index, without touching your worktree, index or branches.

The Web UI is served at `/` from files embedded in the exe: projects (with search, attention inbox and collapsible
groups) and their sessions in the sidebar, open sessions as tabs, flexible workspace layouts (`Foco`, `Split`,
`Spotlight`, and `Grid` up to 6 panes side by side via Shift-click or the grid button), a live **Quadro** (`#/quadro`),
a `Ctrl+K` command palette, side-by-side/unified diff review with syntax highlighting, queued follow-up prompts,
themes (see "Interface" below), and live plan/subtask/diff/merge/resume controls. Groups are saved in `ui-state.json`
under the data directory (`GET`/`PUT /ui/groups`). It is written in Preact + TypeScript in
`src/Capataz.Web` and **the built files are committed** in `src/Capataz.Server/wwwroot` (fixed names `app.js`,
`app.css`), so building the exe needs no Node. To change the UI: `cd src/Capataz.Web && npm install --include=dev`,
`npm run dev` (Vite on :5173, proxying the API to a server on :5317) and `npm run build` to refresh `wwwroot`.
`npm test` runs the unit tests (Vitest, in `src/Capataz.Web`) and `npm run typecheck` the types. The chat shows the activity of each
subtask as a timeline (actions, test cards, failures) built from `tool.call` events, with the raw output in a separate Console.
To check it by eye without touching your data, seed a throwaway data directory with `UiDemoSeeder` (a test that does nothing unless
`CAPATAZ_UI_SEED` and `CAPATAZ_UI_REPO` are set): it writes a running job, a finished one, one with a failed test, an old one with only the
raw log and one with 2,000 calls, and lists their ids in `seeded.txt`. Start the server on it with `Capataz__DataDirectory=<dir>` and
`Capataz__Port=<other port>`; `UiCapture` takes the screenshots.
The server answers only to the hosts `127.0.0.1`, `localhost` and `[::1]` (421 otherwise).

New routes: `GET /health`, `GET /jobs?limit=`, `GET /stats?from=&to=`, `GET /stats/advisor?from=&to=`, `GET /budget`, `POST /admin/stop`.

**Subscription usage.** `GET /usage` returns one entry per usage source: Claude, Codex, Antigravity (one per model
group), the Gemini free tier, OpenRouter, DeepSeek, your own usage meters and monthly spending. It never waits for a
network or process read: it returns the last reading (`checking: true` before the first one) and refreshes in the
background; a source that fails reports `error`. The sidebar draws those entries as icons, with an alert from 75% used.
In Settings, "Limites e cotas" > "Ícones de uso" sets each icon to automatic, always or never and changes the order
(stored in this browser only); the statistics screen keeps listing everything. Other providers can be shown with
usage meters (an HTTP endpoint or a command), see [docs/config.md](config.md#usage-meters).

The subscription routes remain: `GET /claude/usage` (`claude -p "/usage"`, no model call), `GET /codex/usage`
(`codex app-server`, `account/rateLimits/read`, no model call) and `GET /antigravity/usage` (`agy usage --json`, no
model call), all in the same format (`{ windows, fetchedAt, error }`) and cached for a minute. If the Claude call ever
reaches a model, the server stops asking until the next restart. A failed read keeps the last windows and reports
`error`. DSH has no subscription quota; its DeepSeek balance appears in `GET /usage`.

**Web UI endpoints.** The screen remembers folders and per-project commands in `<DataDirectory>/ui-state.json`
(never in your repository).

| Method | Path | Notes |
|---|---|---|
| `GET` | `/jobs?repo=<path>&limit=` | `repo` filters by repository (case-insensitive, `\` and `/` equal, trailing slash ignored); each item also has `reason`, `failureKind` and `skipPlan` |
| `POST` | `/jobs/{id}/discard` | Deletes the integration and subtask branches of a finished job: `200 { "deleted": [...] }`, `404` unknown, `409` still running. Never touches your branch |
| `GET` | `/ui/folders` | `{ "last", "recent" }` (up to 10, most recent first) |
| `POST` | `/ui/folders` | Body `{ "path" }`; returns the project info (`path`, `name`, `isRepo`, `testCommand`, `buildCommand`, `configured`, `commandSource`: `config`, `saved`, `detected` or `none`). Only a git repository is remembered; anything else answers `200` with `isRepo:false` |
| `GET` | `/ui/remote?path=` | `200 { "behind": { "upstream": "origin/main", "remoteCommit": "<sha>" } }`, or `{ "behind": null }` when there is nothing to warn about (see "Remote behind warning") |
| `POST` | `/local-git` | Also `/ui/local-git`. Body `{ "repoPath", "prompt", "confirmation"? }`, only from loopback. Without `confirmation`, the preview: `{ matched, branch, files, staged, chosen, message, suggested, remote, commits, confirmation }` (no `confirmation` when there is nothing to do); with it, the action: `commit`, `pushed` and, when the push failed after the commit, `partial`. `blocked: { code, message, detail? }` says why nothing was done; `{ "matched": false }` is a text about something else. See "Commit and push of your checkout" |
| `GET` | `/ui/project?path=` | Project info without remembering the folder. Commands come from `.capataz.json`, else from `ui-state.json`, else from detection (.NET, Node, Python, Rust, Go), which is then saved |
| `PUT` | `/ui/project` | Body `{ "path", "testCommand", "buildCommand" }`; saves to `ui-state.json`; both commands are optional (empty test = no tests). `400` if the path is not a repository |
| `POST` | `/ui/pick-folder` | Opens a folder dialog on the server machine (Windows only): `200 { "path" }`, `204` cancelled, `501` no dialog available (type the path), `403` if the request is not from loopback |
| `GET` | `/ui/browse?path=` | Subfolders for the project picker: `{ "path", "parent", "isRepo", "entries": [{ "name", "path", "isRepo" }] }`; without `path`, the user folder and drives. `404` unknown folder, `403` if the request is not from loopback |
| `GET` | `/ui/repos` | Git repositories next to the recent projects and in the usual places under the user folder (one level deep); `403` if the request is not from loopback |
| `GET` | `/ui/workers` | Registered workers from `WorkerCatalog` ordered by `costRank`: `[{ name, description, billing, costRank, direct, needsPlan, answersInPlace, healthy, circuitOpenUntil?, unhealthyReason? }]`; `unhealthyReason` only when not healthy (first line, at most 200 characters) |

### Projetos e sessões (Workspaces)

O Capataz implementa **Projetos** (conhecidos como Workspaces no backend, estilo Claude/ChatGPT Projects) para organizar trabalho em múltiplas frentes no mesmo repositório.

**Conceitos:**
- **Projeto (Workspace)**: contêiner persistente com contexto compartilhado (instruções vivas, caminhos do repo, notas e arquivos externos), política de memória (`inherit` vs `project_only`) e defaults operacionais (branch base, worker/model padrão, comandos de teste/build, auto-merge).
- **Repositório (repoPath)**: pasta git vinculada opcionalmente a um projeto; vários projetos podem apontar para o mesmo repositório.
- **Sessão (Thread)**: histórico isolado de conversa, worktree e branch; pertence a zero ou um projeto.

**Endpoints REST:**
- `GET /workspaces?includeArchived=false` — lista projetos com contagem de sessões ativas e itens de contexto
- `POST /workspaces` — cria projeto (`201` + detalhes)
- `GET /workspaces/{id}` — detalhes do projeto com itens de contexto
- `PUT /workspaces/{id}` — atualiza nome, descrição, repo, branch base, instruções, `instructionsMode`, `memoryMode`, defaults e `archived`
- `DELETE /workspaces/{id}` — exclui projeto; sessões vinculadas ficam soltas (`WorkspaceId = null`)
- `POST /workspaces/{id}/pause` e `POST /workspaces/{id}/resume` — pausa (com `reason`, `until` e `running` opcionais) e reativa o projeto; ver [jobs.md](jobs.md), "Pausing a project"
- `POST /workspaces/{id}/context` — adiciona item `repo_path`, `note` ou `file`
- `DELETE /workspaces/{id}/context/{itemId}` — remove item de contexto
- `POST /workspaces/{id}/files` — anexa um arquivo de texto/markdown como item de contexto `file`
- `POST /workspaces/{id}/instructions/refresh` — sintetiza uma nova versão das instruções com IA (`forceApply` opcional)
- `POST /workspaces/{id}/instructions/accept` — aplica a proposta pendente como instruções ativas
- `POST /workspaces/{id}/instructions/discard` — descarta a proposta pendente e mantém as instruções atuais
- `POST /workspaces/{id}/instructions/revert` — restaura a versão anterior (`previousInstructions`) como proposta
- `GET /threads?workspaceId=&includeArchived=false` — lista metadados de sessões
- `PATCH /threads/{rootId}` — atualiza `workspaceId` (ou `clearWorkspace: true` para solta), `title`, `pinned`, `archived`; registra `movedFromWorkspaceId` ao mover
- `POST /threads/{rootId}/split` — gera `ThreadSplitSeed` com resumo da conversa (~4k chars), `workspaceId`, `repoPath`, `suggestedBaseRef`
- `POST /jobs` — aceita `workspaceId` opcional no corpo

**Instruções vivas (`instructionsMode`):**
- `manual`: só muda quando você edita as instruções no Hub (ou via `PUT /workspaces/{id}`)
- `suggest`: a IA propõe novas instruções ao final de cada sessão; a proposta fica em `pendingInstructions` e você aprova (Aplicar) ou Descarta no Hub
- `auto`: a IA atualiza e aplica as instruções sozinha ao final das sessões, mantendo `previousInstructions` para Reverter

Campos de suporte: `pendingInstructions`, `pendingInstructionsReason`, `pendingInstructionsAt`, `previousInstructions`,
`instructionsUpdatedAt` e `jobsSinceInstructionsUpdate`. O botão **Atualizar com IA** dispara `instructions/refresh`
imediatamente, sem esperar o fim de uma sessão.

**Isolamento de memória (`memoryMode`):**
- `inherit` (padrão): sessões leem memórias globais do repo + memórias do próprio projeto
- `project_only`: sessões leem **apenas** memórias criadas dentro deste projeto (isolamento total)

**Web UI:**
- **Project Hub** (`#/projeto/<id>`): composer ancorado, abas Instruções/Conhecimento/Configurações, lista filtrável de sessões (Ativas/Fixadas/Arquivadas)
- **Instruções**: seletor de modo (Manual/Sugerir/Automático), botão **Atualizar com IA**, banner **Proposta pendente** com Aplicar/Descartar e botão Reverter
- **Conhecimento**: formulário de nota/caminho, upload de arquivo externo (Markdown/texto/código) e colagem de texto como arquivo
- **Sessões**: títulos automáticos gerados por IA ao criar a sessão (`ThreadTitleGenerator`)
- **Sidebar** (3 zonas): Atenção → Projetos (colapsáveis, com `+` para nova sessão) → Sessões soltas (sem duplicação: sessões em projetos saem da lista solta)
- **Drag-and-drop**: arraste sessão sobre projeto (auto-expand 500 ms) ou zona solta
- **Menu `...` na sessão**: Renomear, Mover para projeto…, Fixar/Desafixar, Arquivar, Separar
- **Pane header**: badge do projeto (abre Hub) + aviso "Movida de X" quando aplicável
- **Composer `/separar`**: bifurca a sessão atual criando nova com resumo de contexto (`POST /threads/{rootId}/split`)
- **CommandPalette (`Ctrl+K`)**: Novo projeto, Abrir projeto…, Mover sessão atual para projeto…, Separar sessão atual

### Interface

- **Sessão única**: conversa e código acontecem na mesma sessão. A pasta fica no topo do painel e pode ser escolhida,
  trocada ou tirada; a troca vale na próxima mensagem e só é aceita sem entrega pendente (faça o merge ou descarte antes).
  Sem pasta, a sessão é só conversa.
- **Lista de sessões**: por estado (Sua vez, Rodando, Fixadas, Recentes) ou por projeto.
- **Modos** (menu no composer): `Auto`, `Só conversar`, `Alterar`, `Só planejar`, `Planejar e executar`, `Sem plano`.
  `Só conversar` é uma trava e continua ligado depois do envio; os demais modos de turno voltam a `Auto`.
- **Atalhos**: `Ctrl+K` paleta de comandos; `Ctrl+B` recolhe ou mostra a lista de sessões; `Ctrl+.` mostra só a conversa
  (e volta).
- **Temas** (Configurações, Aparência): Prumo (padrão), Cal (claro), Planta, Slate, Dracula ou Meu tema (seis cores,
  com importação e exportação em JSON). Também dá para trocar as fontes, o tamanho do texto (12 a 18) e a densidade.
- **Painel da direita** (por sessão): abas Diff, Atividade, Decisões, Contexto, Equipe e Documento, conforme o que a
  sessão tem. Fecha com `Esc`; em telas de celular ocupa a tela inteira.
- **Documentos e anexos**: arquivos de texto podem ser anexados à mensagem (até 40.000 caracteres somados); arquivos
  do projeto e respostas longas abrem no painel, onde podem ser lidos e editados.
- **Projetos**: frases prontas na tela vazia preenchem o composer (não enviam) e são editadas nas configurações do
  projeto.
- **Exportar conversa (.md)**: no menu da sessão e na paleta de comandos, com todos os turnos.

**CLI (`capataz` / `capataz mcp`):**
- `capataz workspaces create|list|get|update|delete|pause|resume|context|instructions`
- `capataz workspaces list [--include-archived]`, `capataz workspaces get <id>`
- `capataz workspaces pause <id> [--reason <motivo>] [--until <data>] [--running finish|pause]`, `capataz workspaces resume <id>`
- `capataz workspaces context <id> add [--kind repo_path|note|file]`
- `capataz workspaces instructions <id> refresh [--force-apply]|accept|discard|revert`
- `capataz --workspace <id> run "<prompt>"` — cria a sessão já vinculada ao projeto
- Tools MCP: `capataz_create_workspace`, `capataz_list_workspaces`, `capataz_get_workspace`,
  `capataz_pause_workspace`, `capataz_resume_workspace`, `capataz_refresh_instructions` (e demais operações de workspace expostas pelo servidor MCP)

**Jobs sem plano.** `POST /jobs` aceita `"skipPlan": true`: o lead não é chamado; o job recebe uma subtarefa

**Jobs without a plan.** `POST /jobs` accepts `"skipPlan": true`: the lead is not called; the job gets one subtask
(`main`) that carries the whole prompt, run by the first of `allowedWorkers` (the router's choice, or `dsh`).
Repair, integration and verification run as usual. Omit `skipPlan` to let the router decide;
`escalateOnFailure` (on by default for a change the router runs directly) reruns a failed unplanned job with a plan.
CLI: `--plan` forces the lead, `--skip-plan` skips it (and escalates on failure); they cannot be combined. The CLI
follows the planned job when the first one escalates ("Escalated to planned job <id>").

Optional `<DataDirectory>/config.json` has the same shape as `appsettings.json`.

### Configuration

The code is the only default; `config/base.json` holds only project policy (models, free-tier limits and features), no account or
provider choice. `capataz config show --origin` prints each effective key and the layer it comes from. Details in
[docs/config.md](config.md).

Settings come in layers (code, base, detected, machine, env, cli), each one overriding the one below it:

1. **Base** (`config/base.json` in the repo, also embedded in the binary as a fallback): the defaults shared by every
   machine. It holds no machine paths, no `Budget.MonthlyMoneyUsd`, no `Dsh.Executable` and no API key values. A
   different base file can be pointed to with `Capataz:BaseConfigPath`.
2. **Detected**: what this machine has (Antigravity, `dsh`, Ollama reachable, API keys present, `claude` and `codex` found).
   It switches off what is missing, and gives the lead, the critic and the router a provider the machine has when theirs
   is missing.
3. **Machine** (`<DataDirectory>/config.json`): the exceptions of this machine. It wins over the other two.

Objects merge key by key, arrays and scalars replace, and `null` deletes. A list written as `[]` on a higher layer
replaces the lower list (it does not merge). The provider order is a list (`Capataz:Router:Providers`,
`Capataz:Memory:Providers`); the old `Provider`/`Fallback` and `UseOllama`/`UseOpenRouter` options still work and are
read as lists.

**Settings screen.** The web UI has a Configurações screen (sidebar, or the command palette), with its own menu in
place of the sidebar, a search over every option and a link per section (`#/config/<section>`, e.g.
`#/config/provedores`). Provedores lists the providers in use (real state, model, on/off); each row expands in place into
its options, and "Adicionar provedor" offers the integrated providers that are off. Switching one off takes it off the
list once saved, keeping its options. Changes wait in a save bar: "Salvar e aplicar" validates them, writes the machine file (the previous file is kept
as `config.json.bak-yyyyMMdd-HHmmss`) and restarts the server once no job is running; "Só salvar" writes without
restarting. Each option's "⋯" menu shows its key and the layer its value comes from, and can revert it or promote it to
the base. Sistema has "Remover exceções repetidas", which removes from the machine file what already equals the base or
the detection. API key values are never returned or shown. The endpoints are `GET /config`, `GET /config/capabilities`,
`PUT /config/machine`, `POST /config/machine/prune` and `POST /config/apply`; writes are accepted from loopback only
(remote callers get 403).

**Editing the file by hand.** An edit of `config.json` or `config/base.json` only takes effect after a restart:
`capataz restart`. While one waits, `capataz status`, `capataz doctor`, the desktop tray menu and the settings screen
say so (`configPendingRestart` in `GET /health`, which compares the content of the files with what the server started
with). A `config.json` the new server could not start with (broken JSON, a value of the wrong type) is refused with 409
and the running server stays up.

**Exceptions per machine.** Keep in `config.json` only what differs on that machine, such as
`Budget.MonthlyMoneyUsd` and `Dsh.Executable`. `capataz doctor` prints the base in use (`base:`, with its origin:
repo, embedded or override) and how many keys the machine file holds (`exceções:`).

### Conversation UI, continuation and merge

**Web UI as a conversation.** Each request is a thread: your message, then live cards (plan, subtasks, integration,
tests, delivery). The composer at the bottom takes the next message; a message written in a thread whose last job
was delivered is a **continuation**: `POST /jobs` with `continuesFrom: "<job id>"`. `repoPath` is then optional
(taken from that job) and the new job starts from the previous job's integration branch instead of `HEAD`. A job that
failed as `needs_human` after its work was integrated is continued from that work too; any other failed or cancelled job is
started over from its own base (see [orchestration.md](orchestration.md#guard-repair-and-tool-environment)).
The composer opens a command list with `/`: `/planejar`, `/sem-plano`, `/diff`, `/merge`, `/descartar`,
`/cancelar`, `/pergunta`, `/retomar`, `/novo` (starts a new thread). A thread is the root job plus its continuations and replanned
(escalated) jobs; `JobSummary` carries `continuesFrom`, `escalatedTo` and `integrationBranch`. Open a thread
directly with `#/job/<id>`.

### Conversation context

A continuation carries the whole thread: every earlier job reached through `continuesFrom` (a cycle is detected and
stops the walk), each with its request and the final message of every subtask, whether it was a question or a change.
`<instruction: ...>` markers and `STATUS:` lines are removed from that text. The conversation reaches every worker run
(with or without a plan, questions included), the lead and the repairs.

It is limited to `Capataz:ContextMaxChars` characters (60000). The most recent job has priority; text that does not fit
is cut, marked `[... earlier text cut]`, and the job gets `contextCut: true`, which the Web UI and the CLI show as a
warning. The router sees the last 12000 characters of the conversation, so a short request such as "go ahead" is judged
by what it refers to; a request to carry out a list with several independent items is sent to the lead (`plan: true`).
A commit message has only the subtask title and the task id: neither the prompt nor the conversation goes into git.

### Partial delivery

Each worker is asked to end its final message with `STATUS: complete` or `STATUS: partial - <what is left>` (case and
Markdown formatting are tolerated; without the line the work counts as complete). A successful subtask that reports
`partial` is delivered with `partial` set to what is left, and the job's `partial` gathers those reasons. The Web UI and
the CLI show it as a partial delivery; this is not the step-limit warning (see "Step limit"). The `STATUS` line is
removed from the displayed answer, and a message with nothing but that line is not an answer. The status of the job and
the CLI exit code do not change (a completed job still exits 0), repairs do not read the line, and partial runs are
ignored by the worker history given to the router.

### Remote behind warning

Capataz works on your local checkout, so it warns when that checkout is behind its remote. It runs `git ls-remote` for
the upstream of the current branch, without fetching, with a 5 s limit and no credential prompt, and caches the result
for 60 s. "Behind" means the remote commit does not exist locally or is not an ancestor of `HEAD`. There is no warning
without a remote or upstream, on a detached `HEAD`, offline or on any error.

It never blocks a request. The Web UI checks when you pick a folder or focus the composer and shows the warning next to
it and on the job card; the CLI (`run` and the interactive session) checks before creating the job, and `status` shows
it too. The job records it in `behind` (`{ upstream, remoteCommit }`). To check by hand, use `GET /ui/remote?path=`.

**Merge from the UI.** `POST /jobs/{id}/merge` runs `git merge --no-ff` of the job's integration branch into the
branch checked out in your repository. It is the only action that changes your branch; it runs when you ask
(button "Merge" after a confirmation, or `/merge`) or through the automatic merge below. Answer `{ status, branch, commit, message }`: `200` when
`merged`; `404` `not_found`; `409` for `not_finished` (job still running), `no_integration` (no integration
branch), `dirty` (tracked files with uncommitted changes; untracked files are ignored), `detached` (detached HEAD)
and `conflict` (the merge is aborted and the repository is left as it was, the message lists the files). `outdated`: your
branch has commits the job was not verified with; nothing is merged, and the job is synced with the base and tested again
(`syncing` in the job state), after which you merge again. It does not apply to a folder without git that Capataz adopted, nor to
a job that failed. One merge
runs at a time. Every commit Capataz writes (subtasks, repairs,
integration, `--include-uncommitted` snapshot and merge) uses the git identity configured for the repository; without
one, the fallback `Capataz <capataz@localhost>` is used.

**Automatic merge.** Off by default; turn it on per project ("Merge automático" in the project commands, or
`autoMerge` in `PUT /ui/project`). A job is then merged as soon as it ends if it has a test command that passed, nothing
was reported `partial`, no worker hit the step limit and the diff review (when it ran) approved it. It also requires the
checked-out branch to still have the files the job started from, so what lands is what was tested and earlier unmerged
work of the thread does not go along. Otherwise it is left for you. The job records the outcome in `autoMerge`
(event `job.automerge`).

**Carrying out a plan.** A follow-up such as "agora execute o plano" is sent to the lead, unless the request sets
`skipPlan` or `question`. So is a short go-ahead that points back at the previous answer ("pode fazer as 3", "faz
tudo", "vai com o recomendado") when that answer lists at least 3 numbered steps, phases or waves. Such a job has
`executesPlan: true`, and its lead plans in parallel waves instead of using the fewest subtasks: it covers every step of
the plan, splits phases by disjoint files (up to 5 subtasks per wave, a longest chain of 3), puts shared contracts in a
first subtask and the registration files (DI, routes, project files) in one final integration subtask. A continuation
also takes the project's test and build commands when it has none to inherit.

**Interactive CLI.** `capataz` with no arguments in a terminal opens a session (it starts the server in the
background if needed and uses the folder's `.capataz.json` or detected commands). Text without `/` creates a job;
if the previous job was delivered, it continues it. Job events stream live; Ctrl+C stops following (the job keeps
running), twice at the prompt exits. Commands: `/status [id]`, `/diff [id]`, `/merge [id]`, `/descartar [id]`,
`/cancelar [id]`, `/planejar [text]` (next request goes through the lead), `/pergunta [text]` (next request is a question), `/alterar [text]` (next request changes files), `/novo` (next request does not continue
the previous one), `/jobs`, `/stats`, `/budget`, `/ajuda`, `/sair`. Without an id, commands act on the last job.
Piped input or redirected output does not open the session (the usual usage error appears).

### Router

You only need to write the request. Before creating a job the server asks a router (`claude -p --model haiku` with a
JSON schema, no tools, 30 s timeout) whether it is a **question** (read only) or a **change**, which worker runs it
(`dsh`, `codex` or `claude`), the model and effort, and whether it needs a plan.

- **Explicit fields win** (`question`, `skipPlan`, `allowedWorkers`, `model`, `effort`); the router only fills what is
  missing. It does not run with `planOnly`, when disabled, or when `question`, `skipPlan` and `allowedWorkers` are
  all given. The route selector of the run (`Router:Multidimensional`) keeps a named `model`, with its worker, and a named
  `effort` too: only a repair, a failover or a budget or quota swap changes them.
- **Candidates** are `allowedWorkers`, or `dsh`, `codex` and `claude`, minus those out of quota when the request does
  not fix the workers (see "Quotas and history"). A direct job runs only the chosen worker and,
  for a change, escalates to a plan if it fails. A planned job gives the lead `dsh` and `codex` (never `claude`
  automatically); choosing `claude` always runs directly.
- **Worker by rule** (`Router:WorkerByRules`, on by default): the worker comes from the rule advisor (cheapest
  eligible worker, then quota, history and thread affinity) and is the only one offered to the router model, which only
  classifies the request: question or change, plan, confidence, and the model and effort of that worker. Quota and
  history are then left out of its prompt. A rule worker that cannot run is ignored and the model chooses as before.
- **Simple tasks:** a worker with `SimpleOnly` (`opencode`, over free models) comes first when the request is simple and
  last when it is not, whatever its `CostRank`; thread affinity does not override it. Simple means one short action
  without a new dependency and without signs of harder work (research, analysis, concurrency, security, performance, an
  issue or plan to carry out), and a follow-up that only points at the conversation ("do it") does not count. In a
  planned job the lead is told to give the simple subtasks to these workers. A failover never prefers them.
- **Model and effort:** Claude gets `sonnet` or `opus` and `low`, `medium` or `high`; Codex only an effort; DSH
  neither. They apply only to subtasks run by the chosen worker.
- **Doubt and failure:** an unsure answer becomes a question. A failed, slow or unreadable call, or one the budget
  refuses, falls back to local rules: a question, answered by `dsh`, without a plan. A failure to read quotas or
  history does not discard the router's decision.
- **Budget:** the router call and each `claude` worker run count as Claude calls. If the budget refuses a chosen
  `claude` worker, `codex` is used, or `dsh` when `codex` is not a candidate.

The job state has `decision: { question, worker, model, effort, plan, reason, source, exit }` (`source` is `haiku`,
`rules` or `advisor`; the router's cost is added to the lead cost). The Web UI and the CLI show it as one line,
`leitura|alteração · <worker>[ <model>][ <effort>] · direto|plano`, followed by ` · regras` when the local rules
decided.

**Quotas and history.** Besides the request, the router receives how much of each subscription is used and how each
worker did recently, and is asked to cite in `reason` the signal that weighed in the choice.

- **Quota:** for Claude, the most used window that is not specific to one model; for Codex, the most used of its two
  windows; `dsh` has none. A worker at `AvoidAtPercent` or more is removed from the candidates before the choice; from
  `WarnAtPercent` it stays and the router is told to prefer another. Both apply only when the request does not fix the
  workers, and nothing is removed if no candidate would be left. A request never waits for a quota: the router uses the
  last value read, which is refreshed in the background (the first read happens when the server starts). Without a
  reading, quotas play no part.
- **History:** the tasks finished in the last `HistoryDays` days, per worker, with questions and changes apart, for
  this repository and for all of them: successful runs out of the total and the median duration. A group is shown only
  with `HistoryMinRuns` runs or more. It only informs the router; the code never swaps a worker because of it.
  A success is an approved task. A failure is a rejected task, a timeout, the step limit, a change that altered nothing
  and gave no answer, or, in a job with a single subtask, a failed first job test. Cancelled and interrupted tasks,
  unexpected errors, merge conflicts, partial deliveries and changes that finished with `noChanges` are not counted.

| Setting | Default | Meaning |
|---|---|---|
| `Capataz:Router:Enabled` | `true` | `false` turns the router off |
| `Capataz:Router:Provider` | `claude` | `claude`, `ollama` or `gemini` (HTTP `/models/{model}:generateContent`; neither counts as a Claude call) |
| `Capataz:Router:Fallback` | unset | Fallback provider when the primary router fails or is refused (`codex`, `dsh`, `ollama`, `gemini`, or `claude`) |
| `Capataz:Router:Advisor` | `shadow` | `off`, `shadow` or `on` (see "Rule advisor") |
| `Capataz:Router:Executable` | `claude` | The router CLI |
| `Capataz:Router:Model` | `haiku` | Passed as `--model` |
| `Capataz:Router:WorkerByRules` | `true` | The worker is chosen by rule; the model only classifies the request. `false` = the model also picks the worker |
| `Capataz:Router:ComplexOnly` | empty | Workers kept for complex tasks: never the automatic first choice; a fallback, escalation lead or repair only when the router called the task `complex`. A worker named by the request still runs |
| `Capataz:Router:TimeoutSeconds` | `30` | Time limit of the call; beyond it the local rules decide |
| `Capataz:Router:AvoidAtPercent` | `90` | A worker with this much of its quota used is not a candidate |
| `Capataz:Router:WarnAtPercent` | `75` | From this much used, the router is told to prefer another worker |
| `Capataz:Router:HistoryDays` | `30` | Days of history given to the router |
| `Capataz:Router:HistoryMinRuns` | `3` | Fewer runs than this are not shown to the router |

### No file changed

A change task whose worker commits nothing **succeeds** only when the worker says why, in the last line of its message:

- `STATUS: no_change - <why>`: it only answered, the work was already done, or it lacks the context to act. The task gets
  `noChanges` and the warning `no files changed: <why>`.
- `STATUS: done_outside - <what it did>`: the request was for an action outside the repository, such as calls to a service, and
  it did it. The task also gets `doneOutside`. Nobody checks what was done there, so the job is `unverified`, and the worker is
  told to create no file to report it and to say apart what it did now and what was already done.

There is no repair and no escalation. When every subtask of a job ends this way, the job skips integration and tests and ends
`completed` with `noChanges` and the text in `answer`; it can be continued like a question, and the CLI exits 0. A worker that
changed nothing without one of these lines is sent back in its session (`Capataz:Trajectory:MaxNoChangeNudges`); after that, with a
non-zero exit code or at the step limit, the subtask fails and goes through the repair ladder.

### Commit and push of your checkout

"commit de tudo", "commit do staged", "commit e push", "push" (or the same in English) are not work for an agent, which has an
isolated copy: the server does them in your checkout. The Web UI, `capataz run`, `capataz chat`, `capataz_local_git` (MCP) and
`POST /local-git` read the text with the same rule, show the branch, files, commits and remote, and only act after you
confirm (`capataz run --yes` skips the question). The confirmation is valid for 5 minutes and only while the repository
stays as it was shown.

- The message comes from the request: `commit de tudo com a mensagem "Corrige o login" e push`, `commit -m "..."`, `with the message
  "..."`. In quotes it may have accents, several lines and any length; without quotes it is the rest of the text, and is refused when
  that could be another order ("... mensagem ajustes e push"). Without a message, the preview shows one made from the names of the
  changed files; no code leaves the machine for it.
- "commit do arquivo a.txt e src/b.cs" (or a folder) commits only those, from the root of the repository; what else is staged stays
  staged. A chosen file with only part of its changes staged is refused.
- The hooks `pre-commit`, `prepare-commit-msg`, `commit-msg` and `post-commit` run, over the files of the commit only, and `pre-push`
  on the push. One that fails, changes the files of the commit or passes 110 seconds stops the commit, and its output is shown.
- "commit do staged" commits the index as it is; what is not staged stays loose, also in the same files. "commit de tudo"
  refuses a checkout with only part of the changes staged, so that a careful index is never lost.
- "push" sends the commits that exist and leaves loose changes alone.
- A request that mixes this with something else ("faz o commit e corrige o bug"), or contradicts itself, never
  becomes a job: it is refused with an explanation, also in `POST /jobs` and `POST /tasks`. So is one that starts as a commit or push
  and goes on for more than 200 characters, not counting the message. A question is not read this way.
- What is in the way is said before anything is changed: a detached HEAD, a merge or rebase in progress, unresolved conflicts, no
  upstream, an upstream other than the same branch of `origin`, or a remote with commits you lack.

### Pull and push

A request that asks only for git synchronisation ("faça pull e push", "git pull", "push na main", "sincroniza com o
remoto") is run by the server on the checked-out branch: no router, lead or worker, and no cost. It fetches; when both
sides have commits it merges in a temporary worktree; before a push it runs the job's test command (or the build
command) on the result; only then it fast-forwards your folder and pushes. A conflict or a failed command changes
nothing. It never forces a push, and it stops when the branch has no upstream, when a named `main`/`master` is not the
one checked out, or when `push` alone finds the remote ahead. If the push itself is rejected, the pull stays applied.
"push" alone, without a branch or a pull, is the request of the section above, with a preview and a confirmation.
Anything more than that in the request takes the usual path. `Capataz:GitSync` (default `true`) turns it off. The job
is recorded as a question with `gitSync` set.

### Question mode

A **question** job answers on screen without changing anything (some are answered in the repository folder, see
"Direct answer"; what follows is the other path): no lead or plan, no build or tests, no integration
branch, no repair or escalation. One worker runs the request as a read-only task (DSH with
`--permission-mode read-only`, Codex with `--sandbox read-only`, Claude with only the `Read`, `Glob` and `Grep`
tools); whatever it leaves in its worktree is discarded. The router picks the worker among the allowed ones
(`allowedWorkers` in the API, `--workers` on `capataz run`, `workers` in `.capataz.json`); when the request says it is
a question and the router does not run, the first listed worker answers, or `dsh`.

**Shared worktree.** To avoid a new checkout per question, each repository has one reusable detached worktree in
`<DataDirectory>/qworktrees/{12 hex of the SHA-1 of the repo path}`. It is reset to the job's base commit
(`git checkout --force --detach` and `git clean -fdx`) when a question takes it, is recreated if that fails, and
gets no branch. It serves one task at a time: when it is busy or cannot be prepared (or
`Capataz:ReuseQuestionWorktree` is `false`), the question gets its own temporary worktree and branch, both removed
as before.

**Prompt.** The worker is told to read and search with its file tools (shell only for what they cannot do, such as
git history), to call independent tools in the same step and, when `Capataz:Lead:RepoMap` is on, to start from the
repository map sent in the prompt (the same map the lead receives, limited by `Capataz:Lead:RepoMapMaxChars`).

**Live progress.** While the worker runs, the Web UI subtask card and the CLI status line show its latest tool call
(`worker.activity`, see "Server-Sent Events"; DSH only), for example `passo 3 - lendo src/a.cs` in the CLI. It is not
stored, so a finished job does not replay it. The CLI status line needs a real console.

- **Web UI:** by default only the prompt is sent and the router decides. The composer has "auto" controls for mode
  (read or change) and plan, a worker selector (auto, `dsh`, `codex`, `claude`), and `/pergunta [text]`.
- **CLI:** `capataz run --question "<question>"` (not combinable with `--plan-only` or `--worker`) or `--change`, and
  `/pergunta [text]` or `/alterar [text]` in the interactive session. Without them the router decides, except that a
  prompt opening with a plain order to change ("crie o arquivo X", "fix the bug") is never run as a question.
- **API:** `POST /jobs` with `"question": true` or `false` (`testCommand` and `buildCommand` are ignored for a
  question; `planOnly` is rejected with `true`). Omitted, the router decides. The job state has `question` and
  `answer`; items of `GET /jobs` have `question`.

Uncommitted changes: a change sent from the web app that starts from the checkout takes them along
(`"includeUncommitted": true` in `POST /jobs`; on the CLI, `capataz run --include-uncommitted`). Merging such a job
commits only what the worker did and leaves your changes uncommitted; if the worker edited the same lines, the merge
is refused until you commit them. It is never merged automatically. A continuation of a delivery builds on that
delivery and does not take later uncommitted changes.

Limits: outside a direct answer a question only sees what is committed,
and it cannot run tests, builds or the project. A question that hits the step limit or otherwise fails is not retried;
`answer` keeps the last text the worker produced, if any. A completed question can be continued: a follow-up question
or change request receives the earlier conversation (see "Conversation context").

Screenshots: [`ui/conversa-vazia.png`](ui/conversa-vazia.png), [`ui/conversa-fio.png`](ui/conversa-fio.png).

**Budget** (`Capataz:Budget`, no limit by default): `MonthlyMoneyUsd` (workers and leads in `MoneyWorkers`, default
`dsh` and `copilot`; a paid lead adds to the spend but is never refused by it),
`ClaudeCallsPerDay`, `ClaudeCallsPerWeek` (router, lead and Claude worker calls), `WarnFraction` (0.8). At the money limit a paid worker is swapped for
the first allowed `SubscriptionWorkers` entry (`budget.blocked`, `swapped`) or refused (`budget_exceeded`). At a
Claude-call limit the lead and the rung 2 escalation are refused unless the job has `forceClaude`; the money limit
is never lifted by it. Warnings (`budget.warning`) are emitted once per kind and period.

**Fix.** A subtask that finishes without changing a file now triggers repair with `no_changes` instead of `build_failed`.

**Dependency install.** The verification worktree is a clean checkout without `node_modules`, so when the command
uses Node (`npm`, `npx`, `pnpm`, `yarn`, `node`) and does not install by itself, the backend first runs `npm ci`,
`pnpm install --frozen-lockfile` or `yarn install --frozen-lockfile`, dev dependencies included, in the root (or, without
a root lockfile, in each subfolder that has one). Nothing to configure. If the install fails, verification fails and the
tests do not run.

**Lockfile sync** (`Capataz:DependencySync`). Workers only edit, so a worker that adds a dependency cannot update the
lockfile. After a worker's (or repair's) commit, for each changed manifest that has the rule's lockfile next to it,
the backend runs the rule's command in that folder, commits the result (`capataz: sync lockfiles`) and only then
verifies. Each run is a `dependencies.synced` event; a failed sync does not stop the task (verification fails with
the real error and goes to repair). Defaults: `package.json` + `package-lock.json` →
`npm install --package-lock-only --ignore-scripts --no-audit --no-fund`; `package.json` + `pnpm-lock.yaml` →
`pnpm install --lockfile-only --ignore-scripts`. `Enabled` (true), `TimeoutSeconds` (300), `Rules` (list of
`{ Manifest, Lockfile, Command }`; configured rules replace the defaults).

**Acceptance (2026-11-24, [docs/M3-acceptance.md](M3-acceptance.md)).** 241 tests pass (3 real-CLI tests
skipped without `CAPATAZ_REAL=1`). Real happy path: `Completed` in 51 s for US$ 0.239, peak RAM of the process
tree 710 MB.

**Budget guard with real workers (2026-12-10, issue #4).** Separate instance, `MonthlyMoneyUsd=0`,
`ClaudeCallsPerDay=0` (`Dsh:CheckBalance=false`, so the guard acts instead of the balance check). (1) `--workers dsh,codex
--skip-plan`: the subtask planned on `dsh` ran on `codex` (`route.reason = budget_swap`), approved, US$ 0.034. (2)
`--plan --workers codex`: the Claude lead was refused and the codex lead planned (`lead_fallback`), approved, US$ 0.12.
(3) `--workers dsh` only: failed in 0.9 s with `budget_exceeded: monthly money limit of 0 USD reached`, nothing spent.
