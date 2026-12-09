# Plano: Otimização de workflow, modelos e providers (relatório completo, ondas 1+2+3)
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: otimizacao-workflow-providers | Criado: 2026-12-08 | Limite de turnos: 40
Verificação final: `dotnet build Capataz.sln && dotnet test Capataz.sln && cd src/Capataz.Web && npm run build`
Sujos antes: ?? "reports/Otimização de workflow, modelos e providers.md"

Fonte: `reports/Otimização de workflow, modelos e providers.md` (cada tarefa cita os itens: §1#n = tabela da seção 1; §2.x/§3.x = subseções).
Amostras reais das CLIs (capturadas em 2026-12-08, caminhos sanitizados) em
`C:/Users/davil/AppData/Local/Temp/claude/s/177430546949/scratchpad/cli/fx/` → T1 copia para `tests/Capataz.Tests/Fixtures/cli/` (o csproj já copia `Fixtures\**`).
Achados das amostras (valem como contrato de formato):
- `codex exec --json`: `item.started`/`item.completed` com `item.type` = `command_execution` (`command`) | `agent_message` (`text`); `turn.completed.usage` {input_tokens, cached_input_tokens, cache_write_input_tokens, output_tokens, reasoning_output_tokens}. stderr imprime "Reading additional input from stdin...".
- `claude -p --output-format stream-json --verbose`: linhas `type` = `system` (subtypes hook_*, init, thinking_tokens, permission_denied), `assistant` (`message.content[]` com `type` = `tool_use` {name,input} | `text` | `thinking`), `user` (tool_result), `rate_limit_event` (`rate_limit_info.unifiedWindows.five_hour.utilization`, `.seven_day.utilization`, fração 0–1, `resetsAt` epoch s), e a linha final de resultado (`result`, `total_cost_usd`, `usage` com cache_creation/cache_read, `modelUsage`, `structured_output` quando há schema). Flags confirmadas no help: `--fallback-model`, `--exclude-dynamic-system-prompt-sections`, `--disable-slash-commands`, `--strict-mcp-config`; `--max-turns` não aparece no help mas já é usado pelo ClaudeLead.
- `agy -p --output-format stream-json`: linhas `{"event":"init"|"step_update"|"result"}`. `step_update.step_type` = `user_input` | `agent_response` (`text_delta`, `usage`{input_tokens,output_tokens,thinking_tokens,cache_read_tokens}) | `tool` (`tool_name`, `state` ACTIVE/DONE, `tool_info.parameters` {Path|CommandLine}). `result.result` = {status:"SUCCESS", response, num_turns, usage}. `--mode plan` respondeu pergunta sem editar. Modelos: `agy models` (ex.: `claude-sonnet-5-5-low`, `gemini-4-neon-low`). Prompt por stdin (README) ou `-p=<texto>`; `-p <texto>` separado quebra.
- `dsh --profile headless --json`: `{"type":"session"|"status"|"final"}`; sem saldo hoje (402 QUOTA), então não há amostra de tool_call nova (parser dsh atual já cobre). Modelo só via `--patch` (`agent-default-model.config.model`; padrão `deepseek-flash`). Não há chave de "non-thinking" no schema do dsh: fora de escopo.
- `codex app-server` (JSON-RPC por linha): `initialize` → `initialized` → `thread/start` {cwd, sandbox, approvalPolicy, ephemeral, model?} → `result.thread.id`; `turn/start` {threadId, input:[{type:"text",text}], effort?, model?}; notificações `turn/started`, `item/started`/`item/completed` (`item.type` = userMessage | agentMessage {text, phase: commentary|final_answer} | commandExecution {command} | fileChange), `item/agentMessage/delta`, `thread/tokenUsage/updated` {tokenUsage.last/total}, `turn/completed` {turn.status, turn.error}; pedidos do servidor (aprovação) chegam com `id`+`method` e exigem resposta. Dois turnos no mesmo thread funcionaram, mas o 2º não lembrou o 1º ("I don't know"): reuso de `threadId` entre execuções fica FORA do escopo; o ganho entregue é o processo quente.

## Contratos
Criados na Onda 0 (T1), salvo indicação. Todo campo novo em record persistido entra no FIM com default (replay de log antigo).
- `src/Capataz.Core/Events/JobEvents.cs`:
  - `JobEventTypes.JobAccepted = "job.accepted"`; `record JobAccepted(CreateJobRequest Request)`.
  - `JobEventTypes.JobMerged = "job.merged"`; `record JobMerged(string? Commit, string Source)` (Source: "ui" | "cli" | "mcp" | "auto").
  - `JobEventTypes.JobDiscarded = "job.discarded"`; `record JobDiscarded(IReadOnlyList<string> Deleted)`.
  - `JobEventTypes.JobSyncStarted = "job.sync.started"`; `record JobSyncStarted()`.
  - `JobVerifyFinished(..., bool Reused = false)`.
  - `CriticFinished(CriticReview Review, string? Skipped = null)` — quando o crítico não roda/falha: `Review = new CriticReview(true, "", [], provider, ms)` e `Skipped` = motivo.
  - `CriticReview(..., TokenUsage? Tokens = null, decimal? CostUsd = null)`.
  - `PlanApproved(..., IReadOnlyDictionary<string,string>? Workers = null)` (troca de worker por subtarefa).
  - Nenhum evento novo entra em `IsTerminal`.
- `src/Capataz.Core/Jobs/JobState.cs`: `JobStatus.Preparing`; Fold aceita `job.accepted` como primeiro evento (Status=Preparing, prompt/repo do request) e `job.created` depois; `job.merged` → `Merged = true`; `job.discarded` → `Discarded = true`; `job.sync.started` → `Syncing = true`; `job.synced` → `Syncing = false` e `LastSync` = payload; `CriticFinished.Skipped` → exposto em `ReviewSkipped`.
- `src/Capataz.Core/Api/ApiModels.cs`: `JobSummary(..., bool Discarded = false)`.
- `src/Capataz.Core/Orchestration/TaskPriority.cs`: `public enum TaskPriority { Interactive, Batch }`.
- `src/Capataz.Core/Orchestration/ProcessSlots.cs`: `public sealed class ProcessSlots(int max)` com `Task<IDisposable> AcquireAsync(CancellationToken ct)` (max ≤ 0 = sem limite). Usado por RepairEngine, DirectAnswerer, DiffCritic como parâmetro opcional `ProcessSlots? slots = null` no construtor.
- `src/Capataz.Core/Budget/RateLimitTelemetry.cs`: `public sealed record RateLimitSnapshot(string Source, double? FiveHourUtilization, double? SevenDayUtilization, DateTimeOffset? FiveHourResetsAt, DateTimeOffset? SevenDayResetsAt, DateTimeOffset At)`; `public sealed class RateLimitTelemetry { void Report(RateLimitSnapshot s); RateLimitSnapshot? Latest(string source); }` (thread-safe).
- `src/Capataz.Core/CapatazOptions.cs` (defaults conservadores; T21 liga os que o relatório pede):
  - `ClaudeWorkerOptions`: `string? FallbackModel`, `int? MaxTurns`, `bool StablePrefix = true`.
  - `LeadOptions`: `bool ExcludeDynamicSections = true` (comportamento atual), `string? FallbackModel`; `Provider` passa a aceitar `"antigravity"`; nova `AntigravityLeadOptions Antigravity` {Executable="agy", Model="claude-sonnet-5-5-low", TimeoutSeconds}.
  - `CodexWorkerOptions` (já existe em `src/Capataz.Core/Workers/CodexWorker.cs`; T5 acrescenta lá, não em CapatazOptions.cs): `bool UseAppServer = false`, `int AppServerIdleSeconds = 600`. A configuração liga isso por `CapatazOptions.CodexUseAppServer` e `CodexAppServerIdleSeconds` (T21).
  - `DshOptions`: `string? Model`, `Dictionary<string, ModelPrice> ModelPrices`.
  - `AcpWorkerOptions`: `bool Pooled = false`, `int IdleSeconds = 600`, `string? Model`.
  - Nova `AntigravityOptions Antigravity` em `CapatazOptions`: `Executable="agy"`, `string? PermissionsJson`, `string? Instructions`, `string? FailOnOutput`, `int TimeoutSeconds`, `Dictionary<string, AntigravityProfileOptions> Profiles` (vazio por padrão); `AntigravityProfileOptions` {Model, ModelFamily, QuotaScope, Description, CostRank, Effort}.
  - Opções de verificação (seção existente de `MaxConcurrentVerifications`): `bool WarmPool = false`.
  - `LeadOptions`/RepoMap: `bool RepoMapSymbols = true`.
- `src/Capataz.Core/Workers/AntigravityStream.cs` (criado por T3): `public static class AntigravityStream { public static AntigravityRun Parse(IEnumerable<string> lines); public static bool IsStreamJson(string line); }`; `public sealed record AntigravityRun(string? FinalText, TokenUsage? Tokens, string? Status, string? ConversationId, int Turns)`.
- `src/Capataz.Core/Workers/CodexAppServerClient.cs` (criado por T5): `public sealed class CodexAppServerClient(string executable, TimeSpan idle, ILogger? log = null) : IAsyncDisposable` com `Task<CodexTurnResult> RunTurnAsync(string cwd, string prompt, bool readOnly, WorkerSettings? settings, Func<string, ValueTask> onLine, TimeSpan limit, CancellationToken ct)` e `Task<string> ReadRateLimitsAsync(CancellationToken ct)` (devolve o JSON bruto da resposta, no formato que `CodexUsageReader.Parse` já lê).
- `src/Capataz.Core/Workers/AcpProcessPool.cs` (criado por T9): `public sealed class AcpProcessPool : IAsyncDisposable` com `Task<AcpLease> AcquireAsync(string name, AcpWorkerOptions o, CancellationToken ct)`.
- `src/Capataz.Core/Jobs/JobService.cs` (T16): `Task<JobState> AcceptAsync(CreateJobRequest request, CancellationToken ct = default)` (valida repoPath/baseRef/continuesFrom, grava `job.accepted`, devolve estado Preparing e prepara em segundo plano; erro de preparo → `job.failed`); `Task<JobExecutePlanResult> ExecutePlanAsync(string jobId, IReadOnlyDictionary<string,string>? workers, CancellationToken ct = default)`; `CreateAsync` continua síncrono (testes/GitSync).
- `src/Capataz.Core/Jobs/JobMerger.cs` (T16): `MergeAsync(string jobId, CancellationToken ct, string source = "ui")`.
- `src/Capataz.Core/Jobs/JobBaseSyncer.cs` (T17): `Task<JobBaseSyncStart> StartAsync(string jobId, CancellationToken ct = default)`; `record JobBaseSyncStart(JobBaseSyncStartStatus Status)`; `enum JobBaseSyncStartStatus { Started, NotFound, Running, AlreadySyncing }`.
- HTTP (T17): `POST /jobs` → `AcceptAsync` (202 imediato); `POST /jobs/{id}/sync-base` → 202 `{status:"started"}`; `?wait=true` mantém a resposta síncrona antiga; `POST /jobs/{id}/execute` aceita corpo opcional `{ "workers": { "<subtaskId>": "<worker>" } }`; `GET /jobs` lê de `JobSummaryCache` (`src/Capataz.Server/JobSummaryCache.cs`, assina `TaskEventHub.SubscribeAll`).
- `src/Capataz.Cli/CapatazClient.cs` (T19): `ExecutePlanAsync(string jobId, IReadOnlyDictionary<string,string>? workers, CancellationToken ct)`, `WaitJobAsync(string jobId, TimeSpan timeout, CancellationToken ct)`; `SyncBaseAsync` passa `?wait=true`.

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓, T6 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln` | correções: 1 (orquestrador: raw string em ActivityFormatsTests; `--ephemeral` em CodexParserTests (T5); dsh sem mudanças em RoutingFlowTests (T3); perguntas como Interactive em QueuedSubtaskRunner (T2))
- [x] Onda 2: T7 ✓, T8 ✓, T9 ✓, T10 ✓, T11 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln` | correções: 2 (orquestrador: `\n` literais em AcpWorkerTests (T9); install idempotente em VerifierWarmPoolTests (T11); redisparo T7: AdvisorShadowTests com mais observações, pois assinatura custa 0)
- [x] Onda 3: T12 ✓, T13 ✓, T14 ✓, T15 ✓, T16 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln` | correções: 2 (orquestrador: variável duplicada em JobRunner (T12); `\n` literais em JobRunnerTests (T12); `TestCommandCompiles` público (T15); redisparo T16 → causa no pico da T7: AdvisorShadowTests com PeakMultiplier=1)
- [x] Onda 4: T17 ✓, T18 ✓, T19 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln && cd src/Capataz.Web && npm run build` | correções: 2 (orquestrador: raw string em McpConcurrencyTests (T19); redisparo T17: 8 testes liam o estado na resposta 202, ajustados para esperar o preparo)
- [x] Onda 5: T20 ✓, T21 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln && cd src/Capataz.Web && npm run build` | correções: 1 (orquestrador: ContractsWave0Tests passou a esperar WarmPool=true, default ligado pela T21)

Regra de testes para todas as tarefas: testes novos vão num arquivo próprio da tarefa (`tests/Capataz.Tests/<Assunto>Tests.cs`, listado na tarefa); teste existente só é editado se estiver na lista da tarefa.

## T1
- O que: criar todos os Contratos marcados "Onda 0" acima (eventos, Fold, JobSummary, TaskPriority, ProcessSlots, RateLimitTelemetry, opções). Copiar as 7 fixtures de `C:/Users/davil/AppData/Local/Temp/claude/s/177430546949/scratchpad/cli/fx/` para `tests/Capataz.Tests/Fixtures/cli/`. Testes do Fold para os eventos novos (job.accepted antes de job.created, merged, discarded, sync, critic skipped) e replay de log sem os campos novos.
- Arquivos: src/Capataz.Core/Events/JobEvents.cs, src/Capataz.Core/Jobs/JobState.cs, src/Capataz.Core/Api/ApiModels.cs, src/Capataz.Core/CapatazOptions.cs, src/Capataz.Core/Orchestration/TaskPriority.cs (novo), src/Capataz.Core/Orchestration/ProcessSlots.cs (novo), src/Capataz.Core/Budget/RateLimitTelemetry.cs (novo), tests/Capataz.Tests/Fixtures/cli/* (novos), tests/Capataz.Tests/ContractsWave0Tests.cs (novo)
- Depende de: —
- Pronto quando: build verde; testes novos passam; nenhum default de comportamento muda.
- modelo: sonnet | esforço: medium

## T2
- O que: §1#1. `WorkerActivityParser.Feed` reconhece, além do dsh: codex exec (`item.started` command_execution/file_change), claude stream-json (`assistant` com `tool_use`), agy (`step_update` tool ACTIVE com `tool_name`/`tool_info.parameters`), codex app-server (`item/started` commandExecution/fileChange). Em `TaskOrchestrator`, linha JSON não reconhecida pelo parser não deve mais pular o detector quando for evento de ferramenta. §2.3: `TaskQueue` com 2 níveis (`TaskPriority`), perguntas entram como Interactive. Testes com as fixtures (`StuckDetector` dispara A→A com repetição de tool_use sintetizada a partir delas).
- Arquivos: src/Capataz.Core/Workers/WorkerActivityParser.cs, src/Capataz.Core/Orchestration/TaskOrchestrator.cs, src/Capataz.Core/Orchestration/TaskQueue.cs, tests/Capataz.Tests/WorkerActivityParserTests.cs, tests/Capataz.Tests/ActivityFormatsTests.cs (novo), tests/Capataz.Tests/TaskQueuePriorityTests.cs (novo)
- Depende de: T1
- Pronto quando: cada fixture gera ≥1 `WorkerActivity`; fila atende Interactive antes de Batch; testes passam.
- modelo: sonnet | esforço: medium

## T3
- O que: §1#3 `WorkerDefaults.Resolve` infere `ModelFamily` de `o.Command?.Model` (via `ModelFamilies.Of`) quando `o.ModelFamily` é nulo. §1#4 `CommandWorker`: quando a saída é stream-json do agy, `FinalMessage` = texto do `result` (via `AntigravityStream`), e `EnsureEditOnly` só se `!WorkerPrompts.IsReadOnly(prompt)`. Criar `AntigravityStream` (contrato), lendo também `cache_read_tokens`. Defaults: `claude` e `dsh` com `AnswersInPlace = true`; `codex` com `Models` (padrão + variante rápida existente no catálogo, sem inventar nome: usar lista configurável e vazia se não houver) e `dsh` com `Models = ["deepseek-flash","deepseek-v4-pro"]`. Entradas sintéticas para `Antigravity.Profiles` (nome do perfil, Billing Subscription, QuotaSource "antigravity", QuotaScope e ModelFamily do perfil) em `Resolve`/`KnownNames`.
- Arquivos: src/Capataz.Core/Workers/CommandWorker.cs, src/Capataz.Core/Workers/WorkerCatalog.cs, src/Capataz.Core/Workers/ModelFamilies.cs, src/Capataz.Core/Workers/AntigravityStream.cs (novo), tests/Capataz.Tests/CommandWorkerTests.cs, tests/Capataz.Tests/WorkerCatalogTests.cs, tests/Capataz.Tests/AntigravityStreamTests.cs (novo)
- Depende de: T1
- Pronto quando: fixture agy → FinalMessage limpo e tokens; `agy` com Model sonnet → família "anthropic"; testes passam.
- modelo: sonnet | esforço: medium

## T4
- O que: §3.2. `ClaudeWorker` e `ClaudeLead` em `--output-format stream-json --verbose`; lê linhas em tempo real (repassa a `onProgress` para atividade/detector), parse final pela linha de resultado (structured_output no lead), `rate_limit_event` → `RateLimitTelemetry.Report` (parâmetro opcional `RateLimitTelemetry? telemetry = null` no construtor). `ClaudeEnvironment.Overrides()` com `CLAUDE_CODE_DISABLE_GIT_INSTRUCTIONS=1` e `CLAUDE_CODE_DISABLE_ATTACHMENTS=1` quando `StablePrefix`; argv com `--disable-slash-commands` e `--strict-mcp-config` quando `StablePrefix`; `--fallback-model` e `--max-turns` (worker) quando configurados; `--exclude-dynamic-system-prompt-sections` só se `Lead.ExcludeDynamicSections`. Manter compatibilidade do `Parse` com saída `json` antiga.
- Arquivos: src/Capataz.Core/Workers/ClaudeWorker.cs, src/Capataz.Core/Workers/ClaudeEnvironment.cs, src/Capataz.Core/Jobs/ClaudeLead.cs, tests/Capataz.Tests/ClaudeWorkerTests.cs, tests/Capataz.Tests/ClaudeLeadTests.cs, tests/Capataz.Tests/ClaudeStreamTests.cs (novo)
- Depende de: T1
- Pronto quando: fixture `claude-stream.ndjson` → FinalMessage, tokens (com cache), custo e snapshot 0.26/0.06; testes passam.
- modelo: sonnet | esforço: high

## T5
- O que: §3.3. `CodexWorker`: `--ephemeral`; stderr (sem a linha "Reading additional input from stdin...") nas últimas 5 linhas → `ErrorTail`. Criar `CodexAppServerClient` (contrato): processo `codex app-server` vivo, reinicia se cair, encerra após idle; multiplexa por id/threadId; responde pedidos de aprovação do servidor (accept em workspace-write, decline em read-only); 1 `thread/start` (ephemeral) por execução. Com `UseAppServer`, `CodexWorker` usa o cliente (parâmetro opcional no construtor), emitindo as notificações como linhas para `onProgress`, somando `thread/tokenUsage/updated.last` e pegando o `agentMessage` `final_answer`. `CodexUsage`: se houver cliente, ler cota por `ReadRateLimitsAsync` em vez de subir processo. Testes com processo falso (script) reproduzindo `codex-appserver.jsonl`.
- Arquivos: src/Capataz.Core/Workers/CodexWorker.cs, src/Capataz.Core/Workers/CodexAppServerClient.cs (novo), src/Capataz.Core/Budget/CodexUsage.cs, tests/Capataz.Tests/CodexWorkerArgsTests.cs, tests/Capataz.Tests/CodexAppServerClientTests.cs (novo)
- Depende de: T1
- Pronto quando: duas execuções seguidas usam o mesmo processo; resultado/tokens batem com a fixture; testes passam.
- modelo: sonnet | esforço: high

## T6
- O que: §3.4 item 1. `DshWorker` passa `--patch <tmp.yml>` quando `settings.Model` (ou `Dsh.Model`) começa com "deepseek", reusando `DshLead.PatchYaml` (internal, mesmo assembly), arquivo temporário apagado no finally; preço por modelo via `Dsh.ModelPrices[model]` com fallback para `Dsh.Price`. `settings.Effort` ignorado (sem suporte no dsh). Fixture `dsh-quota-error.ndjson` → FailureReason/ErrorTail com "QUOTA".
- Arquivos: src/Capataz.Core/Workers/DshWorker.cs, tests/Capataz.Tests/DshWorkerTests.cs
- Depende de: T1
- Pronto quando: argv inclui --patch só com modelo; testes passam.
- modelo: sonnet | esforço: medium

## T7
- O que: §1#2 em `BanditAdvisor`: `EstimatedCostUsd = 0` para `WorkerBilling.Subscription`. §3.4 item 2: multiplicador de pico (`PeakWindowsUtc`, 2×) aplicado ao custo de workers Money no `BanditAdvisor` e no `RuleAdvisor` (preferir assinatura no pico); se faltar helper, criar `PriceCalculator.PeakMultiplier(ModelPrice, DateTimeOffset)`. §1#10 `ModelPolicy`: `JobDecisionAsync`/`JobPromptTokensAsync` leem só o `job.created` (cache por jobId) e `ModelFamilies.Of(entry, model)` em :254.
- Arquivos: src/Capataz.Core/Jobs/BanditSelector.cs, src/Capataz.Core/Jobs/RuleAdvisor.cs, src/Capataz.Core/Jobs/ModelPolicy.cs, src/Capataz.Core/Workers/PriceCalculator.cs, tests/Capataz.Tests/BanditSelectorTests.cs, tests/Capataz.Tests/RuleAdvisorTests.cs, tests/Capataz.Tests/ModelPolicyTests.cs
- Depende de: T1, T3
- Pronto quando: com sucesso igual, codex (assinatura) não perde para dsh por custo; pico muda a escolha no RuleAdvisor; testes passam.
- modelo: sonnet | esforço: medium

## T8
- O que: §3.1. `LeadPrompt.Build` na ordem: regras fixas (incluindo as de concisão para TODOS os workers, não só dsh) → JSON/formato → RepoMap → conversa/PriorFailure → sinais dinâmicos (workers permitidos, Signals, BuildCommand, ReproTest) → pedido → PreviousError. `SubtaskPrompt.BuildQuestion`: cabeçalho e instruções fixas → RepoMap → Conversation → Question. `RepoMap`: com `RepoMapSymbols`, outline de símbolos públicos por regex por extensão (.cs, .ts/.tsx/.js, .py, .go, .rs: class/interface/record/enum/função exportada/endpoint `Map*`), respeitando `maxChars`, cache em memória por (repo, commit).
- Arquivos: src/Capataz.Core/Jobs/LeadPrompt.cs, src/Capataz.Core/Jobs/SubtaskPrompt.cs, src/Capataz.Core/Jobs/RepoMap.cs, tests/Capataz.Tests/LeadWorkersTests.cs, tests/Capataz.Tests/ReproPromptTests.cs, tests/Capataz.Tests/QuestionPromptTests.cs, tests/Capataz.Tests/RepoMapTests.cs, tests/Capataz.Tests/PromptOrderTests.cs (novo)
- Depende de: T1
- Pronto quando: teste prova que dois prompts com Signals diferentes têm o mesmo prefixo até o fim do RepoMap; testes passam.
- modelo: sonnet | esforço: medium

## T9
- O que: §1#5 e §3.6. `AcpWorker`: handlers reais `fs/read_text_file` e `fs/write_text_file` confinados a `realWorkDir` (fora dele → erro JSON-RPC; write negado em read-only), envia modelo (`settings.Model ?? options.Model`) se o agente aceitar (`session/set_model` ou campo no `session/new`, tolerante a erro), lê `cacheReadTokens` do usage. `AcpProcessPool`: 1 processo por worker, `session/new` por execução, idle timeout, reinício em falha; `AcpWorker` usa o pool quando `Pooled` (pool como parâmetro opcional do construtor).
- Arquivos: src/Capataz.Core/Workers/AcpWorker.cs, src/Capataz.Core/Workers/AcpProcessPool.cs (novo), tests/Capataz.Tests/AcpWorkerTests.cs, tests/Capataz.Tests/AcpProcessPoolTests.cs (novo)
- Depende de: T1
- Pronto quando: path traversal rejeitado; duas execuções com pool reaproveitam o processo; testes passam.
- modelo: sonnet | esforço: high

## T10
- O que: §3.5. `AntigravityWorker(string name, AntigravityOptions o, AntigravityProfileOptions profile)`: argv `--mode=plan` se read-only, senão `--mode=accept-edits`; `--model=<settings.Model ?? profile.Model>`; `--effort` se houver; `--output-format stream-json`; `--settings <PermissionsJson>` se houver; prompt por stdin (com `Instructions` prefixadas; `EnsureEditOnly` só em edição); parse por `AntigravityStream`; `FailOnOutput` como no CommandWorker. `AntigravityLead : ILead` (`--mode=plan`, `--json-schema` do plano, prompt de `LeadPrompt`), parse de `result.response` com extração de JSON como os outros leads.
- Arquivos: src/Capataz.Core/Workers/AntigravityWorker.cs (novo), src/Capataz.Core/Jobs/AntigravityLead.cs (novo), tests/Capataz.Tests/AntigravityWorkerTests.cs (novo)
- Depende de: T1, T3
- Pronto quando: BuildArguments testado nos dois modos; fixtures agy → FinalMessage/tokens; testes passam.
- modelo: sonnet | esforço: high

## T11
- O que: §2.2 item 1. `Verifier` com `WarmPool`: slots persistentes `verify-pool/{repoHash}/{slot}` (N = MaxConcurrentRuns, mínimo 1); ao adquirir: `checkout --force --detach <commit>` + `clean -fdx -e node_modules -e obj -e bin -e .capataz-deps`; `WorktreeSetup` também no reaproveitamento; `DependencyInstall` grava SHA-256 dos lockfiles no slot e só reinstala se mudou; installs de subpastas independentes em paralelo; .NET: `ArtifactsPath` por slot via variável de ambiente/arg do comando sem alterar o repo do usuário (se inviável, documentar e pular); `_gate` liberado antes de limpeza pesada. Sem `WarmPool`, comportamento atual. `WorktreeManager.RemoveWorktreeAsync`: `git worktree prune` no máximo a cada 60 s por repo.
- Arquivos: src/Capataz.Core/Verification/Verifier.cs, src/Capataz.Core/Verification/DependencyInstall.cs, src/Capataz.Core/Git/WorktreeManager.cs, tests/Capataz.Tests/VerifierGateTests.cs, tests/Capataz.Tests/DependencyInstallTests.cs, tests/Capataz.Tests/VerifierWarmPoolTests.cs (novo)
- Depende de: T1
- Pronto quando: duas verificações seguidas no pool reutilizam o slot e não reinstalam com lockfile igual; testes passam.
- modelo: sonnet | esforço: high

## T12
- O que: §1#3 `RaceArbiter.ReviewAsync` passa `c.Worker`; `RaceOutcome` expõe a `VerificationResult` do vencedor. §1#6 `JobRunner.IntegrateAndFinishAsync`: pula a 2ª verificação quando o commit verificado é o mesmo (reparo IntegrationTest aprovado; vencedor do race sem merge extra) e grava `job.verify.finished` com `Reused=true`. §1#9 sempre grava `critic.finished` (Skipped quando null). §2.1: não reconstruir `Conversation` se já veio no job. §2.2 itens 2 e 4: Lead adquire `SharedWorktreePool` (fallback checkout avulso); `RepoMapAsync`/`LeadWorkersAsync`/`LeadCheckoutAsync` em `Task.WhenAll`; repro e crítico em `Task.WhenAll` quando não há `AutoRepairBlocking` pendente. §3.7: após reparo do crítico, re-verificar e re-rodar o crítico uma vez; se ambos passam, liberar `AutoMergeAsync`. `ModelFamilies.Of(entry, model)` em :162/:678. Se `JobVerifier.cs` precisar de método para gravar verificação reaproveitada, ele está na lista. Também: em JobRunner, passar `leadOptions.RepoMapSymbols` como último argumento de `RepoMap.BuildAsync(..., symbols)` (T8 criou o parâmetro).
- Arquivos: src/Capataz.Core/Jobs/JobRunner.cs, src/Capataz.Core/Jobs/RaceArbiter.cs, src/Capataz.Core/Jobs/JobVerifier.cs, tests/Capataz.Tests/JobRunnerTests.cs, tests/Capataz.Tests/RaceArbiterTests.cs, tests/Capataz.Tests/RaceFlowTests.cs, tests/Capataz.Tests/AutoMergeTests.cs, tests/Capataz.Tests/JobRunnerReuseTests.cs (novo)
- Depende de: T1, T7
- Pronto quando: teste conta 1 execução de testes após reparo aprovado e após race; critic null → evento Skipped; testes passam.
- modelo: opus | esforço: high

## T13
- O que: §1#7 `RepairEngine`: `WorktreeSetup.RunAsync` antes do worker de reparo; `Model`/`Effort` propagados ao `PolicyRequest`; streaming (`worker.output`, `worker.activity` via `WorkerActivityParser`, `verify.output`) pelo store; `StuckDetector`; `ProcessSlots` opcional. §1#10/§1#7 `JobScheduler.RepairAsync` preenche `AllowedWorkers` reais. §2.3 subtarefas prontas ordenadas por maior profundidade/peso de dependentes no DAG.
- Arquivos: src/Capataz.Core/Jobs/RepairEngine.cs, src/Capataz.Core/Jobs/RepairTypes.cs, src/Capataz.Core/Jobs/JobScheduler.cs, tests/Capataz.Tests/RepairEngineTests.cs, tests/Capataz.Tests/JobSchedulerTests.cs, tests/Capataz.Tests/CriticalPathTests.cs (novo)
- Depende de: T1, T2
- Pronto quando: reparo emite worker.output/activity; ordem de agendamento por caminho crítico testada; testes passam.
- modelo: sonnet | esforço: high

## T14
- O que: §1#8 `DirectAnswerer.CanAnswerAsync` consulta `IWorkerHealth.TryAcquire` e budget explicitamente (sem `EligibleAsync([worker])`); em `RepoChangedReason`, refaz a resposta num `SharedWorktreePool` em vez de falhar; `ProcessSlots` opcional. §1#9/§3.7 `DiffCritic`: `ChooseProvider` pula provider com circuito aberto/sem orçamento; `RunDshAsync` usa `Dsh.Price` das opções e grava tokens/custo em `CriticReview`; antes de truncar em `MaxDiffChars`, remover do diff lockfiles e gerados (package-lock.json, pnpm-lock.yaml, yarn.lock, *.min.js, wwwroot/app.js|app.css, arquivos com "generated" no cabeçalho de hunk, `bin/`, `obj/`), citando-os numa linha de resumo; `ProcessSlots` opcional. `ClaudeRouter.RunDshFallbackAsync` usa `Dsh.Price`; aceitar `Router:Fallback = "antigravity"` (ou nome de perfil agy).
- Arquivos: src/Capataz.Core/Jobs/DirectAnswerer.cs, src/Capataz.Core/Jobs/DiffCritic.cs, src/Capataz.Core/Jobs/ClaudeRouter.cs, tests/Capataz.Tests/DirectAnswerTests.cs, tests/Capataz.Tests/DiffCriticTests.cs, tests/Capataz.Tests/RouterTests.cs
- Depende de: T1
- Pronto quando: circuito aberto não é limpo pelo DirectAnswerer; diff com lockfile grande mostra o código; testes passam.
- modelo: sonnet | esforço: medium

## T15
- O que: §2.2 item 3 `JobIntegrator`: com 1 branch, `git branch -f <integration> <commit da subtarefa>` sem worktree nem merge commit. §2.2 item 4 `ReproChecker`: pular a verificação separada de `buildCommand` quando `testCommand` já compila (`dotnet test`, `cargo test`, `go test`, `mvn test`, `gradle test`) e classificar erro de compilação por `CompileErrorPattern`.
- Arquivos: src/Capataz.Core/Jobs/JobIntegrator.cs, src/Capataz.Core/Jobs/ReproChecker.cs, tests/Capataz.Tests/ReproCheckerTests.cs, tests/Capataz.Tests/IntegrationFastPathTests.cs (novo)
- Depende de: T1
- Pronto quando: integração de 1 subtarefa não cria worktree; repro com `dotnet test` roda 1 verificação; testes passam.
- modelo: sonnet | esforço: medium

## T16
- O que: §2.1 `JobService.AcceptAsync` (contrato): valida rápido, grava `job.accepted`, devolve Preparing; preparo em segundo plano roda `Conversation`, `RemoteChecker`, `IssueReader` e sinais em `Task.WhenAll`, chama `EligibleAsync` uma vez reaproveitando o resultado, decide rota e grava `job.created` + `host.Start`; `CancelAsync` cancela job em preparo; falha → `job.failed`. `JobRunnerHostedService`: no início, jobs só com `job.accepted` → `job.failed` "interrupted: preparing". §2.4 item 2: `ResumeAsync` aceita também `needs_human`, `out_of_credit` e `cancelled` (reaproveitando subtarefas concluídas); `ExecutePlanAsync(jobId, workers)` aplica trocas de worker válidas (worker conhecido no catálogo) gravando-as em `PlanApproved.Workers`. `DiscardAsync` grava `job.discarded`; `JobMerger.MergeAsync(..., source)` grava `job.merged`. Também: em JobService, a chamada a `RuleAdvisor.Suggest` passa `At: time.GetUtcNow()` (ou o relógio já injetado) e `Price: options.Dsh.Price` no `AdvisorInput` (T7 criou os parâmetros).
- Arquivos: src/Capataz.Core/Jobs/JobService.cs, src/Capataz.Core/Jobs/JobMerger.cs, src/Capataz.Core/Jobs/Conversation.cs, src/Capataz.Core/Jobs/JobRunnerHost.cs, src/Capataz.Server/JobRunnerHostedService.cs (ou onde a classe estiver), tests/Capataz.Tests/ContinuationAndMergeTests.cs, tests/Capataz.Tests/JobAcceptTests.cs (novo), tests/Capataz.Tests/ResumeWideTests.cs (novo)
- Depende de: T1
- Pronto quando: AcceptAsync retorna antes do preparo (teste com router lento); resume de cancelled reaproveita subtarefas; merge/discard aparecem no Fold; testes passam.
- modelo: opus | esforço: high

## T17
- O que: §2.4 item 1/2 servidor. `POST /jobs` usa `AcceptAsync`; `JobSummaryCache` (contrato) mantido por `SubscribeAll` com carga inicial preguiçosa, `GET /jobs` lê dele (filtro `repo` antes de dobrar); `POST /execute` lê corpo opcional `workers`; `POST /merge` passa source "ui"/"cli"/"mcp" (header `X-Capataz-Client`, padrão "ui"); `JobBaseSyncer.StartAsync` (contrato) roda o sync em segundo plano gravando `job.sync.started`/`job.synced` e streaming de `verify.output`; `POST /sync-base` → 202, `?wait=true` mantém o formato antigo. Também: JobEndpoints (linhas ~48 e ~173) e JobBaseSyncer (~40) aceitam log que começa com `job.accepted` (procurar `job.created` em qualquer posição, como o RepairEngine já faz).
- Arquivos: src/Capataz.Server/JobEndpoints.cs, src/Capataz.Server/JobSummaryCache.cs (novo), src/Capataz.Core/Jobs/JobBaseSyncer.cs, tests/Capataz.Tests/JobBaseSyncerTests.cs, tests/Capataz.Tests/UiAndApiTests.cs, tests/Capataz.Tests/JobListCacheTests.cs (novo)
- Depende de: T1, T16
- Pronto quando: POST /jobs responde 202 com status preparing; GET /jobs não relê streams após aquecer; testes passam (registro DI do cache fica com T21; o teste instancia direto).
- modelo: sonnet | esforço: high

## T18
- O que: §2.4 Web UI. `store.ts`: TYPES + `plan.approved`, `job.escalated`, `race.started`, `race.finished`, `job.repro`, `worktree.setup`, `dependencies.synced`, `job.accepted`, `job.merged`, `job.discarded`, `job.sync.started`, `job.synced`; não abrir EventSource para job terminal; reconectar com `?lastEventId=`; pausar polling com `document.hidden`; `QueuedPrompt` preserva `review`, persiste em localStorage e espera `escalatedTo`; merge/discard vindos do servidor (`merged`/`discarded`) em vez de localStorage; sync-base assíncrono (POST 202 e acompanha `syncing`/`lastSync`). Composer: opções race (2|3), repro, model/effort; debounce de 30 s no `onFocus` → `/ui/remote`. Board: erros visíveis em discard/cancel/resume; botões executar plano e sincronizar. Quotas: orçamento em dinheiro do dsh e cooldown do circuito. Pane: trocar worker por subtarefa antes de executar (corpo `workers`). derive.ts/types.ts: status `preparing`, revisão "ignorada" quando `reviewSkipped`.
- Arquivos: src/Capataz.Web/src/store.ts, src/Capataz.Web/src/types.ts, src/Capataz.Web/src/derive.ts, src/Capataz.Web/src/Board.tsx, src/Capataz.Web/src/Composer.tsx, src/Capataz.Web/src/Quotas.tsx, src/Capataz.Web/src/Pane.tsx, src/Capataz.Web/src/Job.tsx, src/Capataz.Server/wwwroot/app.js, src/Capataz.Server/wwwroot/app.css
- Depende de: T1, T16 (contrato HTTP de T17)
- Pronto quando: `npm run typecheck` verde (o build do bundle roda na verificação da onda).
- modelo: sonnet | esforço: high

## T19
- O que: §2.4 item 3. `McpServer`: despacho concorrente de linhas (escrita em `output` sob lock); ferramentas novas `capataz_wait_job` (SSE até terminal/timeout), `capataz_cancel_job`, `capataz_resume_job`, `capataz_discard_job`, `capataz_execute_plan` (com `workers`); `capataz_create_job` aceita `continuesFrom`, `race`, `reproTest`, `model`, `effort`, `forceClaude`. `CliRunner`: `EnsureServerAsync` antes de iniciar o MCP; `run` expõe `--continue <jobId>`. `CapatazClient`: métodos do contrato; merge envia `X-Capataz-Client: cli|mcp`; `SyncBaseAsync` com `?wait=true`.
- Arquivos: src/Capataz.Cli/McpServer.cs, src/Capataz.Cli/CliRunner.cs, src/Capataz.Cli/CapatazClient.cs, tests/Capataz.Tests/McpServerTests.cs, tests/Capataz.Tests/CliArgsTests.cs, tests/Capataz.Tests/McpConcurrencyTests.cs (novo)
- Depende de: T1, T16
- Pronto quando: `ping` responde enquanto uma ferramenta lenta roda; ferramentas novas listadas e testadas; testes passam.
- modelo: sonnet | esforço: high

## T20
- O que: §2.4 CLI. `LiveRenderer` e `EventRenderer` mostram os 7 eventos ausentes + `job.accepted`, `job.merged`, `job.discarded`, `job.sync.started`. `InteractiveSession`: `/retomar`, `/executar`, continuação também após `Planned`, opções de model/effort/review. Também: registrar `--continue <id>` em `CliArgs.ValueOptions` e no `Usage` de `run` (o CliRunner da T19 já trata a opção).
- Arquivos: src/Capataz.Cli/CliArgs.cs, src/Capataz.Cli/LiveRenderer.cs, src/Capataz.Cli/EventRenderer.cs, src/Capataz.Cli/InteractiveSession.cs, tests/Capataz.Tests/LiveRendererTests.cs, tests/Capataz.Tests/InteractiveSessionTests.cs
- Depende de: T19
- Pronto quando: testes de render cobrem os eventos novos; testes passam.
- modelo: sonnet | esforço: medium

## T21
- O que: integração e defaults. DI: `RateLimitTelemetry`, `ProcessSlots` (tamanho do `ConcurrencyPlanner`), `CodexAppServerClient` (se `UseAppServer`) para `CodexWorker` e `CodexUsageReader`, `AcpProcessPool`, um `AntigravityWorker` por `Antigravity.Profiles`, `AntigravityLead` em `CreateLead` ("antigravity"), `JobSummaryCache` (singleton + hosted), `Verifier.WarmPool`, `ClaudeRouter` com `antigravity` e `dshPrice` (T14), `AcpProcessPool` singleton passado a `new AcpWorker(..., pool)` (T9), `new AntigravityLead(options.Lead.Antigravity)` (T10), `new RepairEngine(..., slots, hub)` com `ProcessSlots` e `TaskEventHub` (T13), idem `ProcessSlots` para DirectAnswerer e DiffCritic, `sp.GetService<SharedWorktreePool>()` no construtor de JobRunner (T12). Defaults do relatório: `Router.Advisor = "hybrid"`, `Repair.CleanCrossFamilyReset = true`, verificação `WarmPool = true`; corrigir testes que fixavam os defaults antigos. README: documentar opções novas (Antigravity.Profiles com exemplo agy-sonnet/agy-gemini, UseAppServer, Pooled, WarmPool, endpoints 202, MCP tools).
- Arquivos: src/Capataz.Server/ServiceCollectionExtensions.cs, src/Capataz.Server/Program.cs, src/Capataz.Core/CapatazOptions.cs, README.md, tests/Capataz.Tests/AdvisorShadowTests.cs, tests/Capataz.Tests/RepairEngineTests.cs, tests/Capataz.Tests/RoutingFlowTests.cs, tests/Capataz.Tests/DiConfigTests.cs (novo)
- Depende de: T2–T20
- Pronto quando: teste de DI resolve todos os serviços novos com perfis agy configurados; suíte inteira verde.
- modelo: sonnet | esforço: medium

## Fora do escopo (com motivo)
- Reuso de `threadId` do codex entre reparos/continuações: amostra real mostrou que o 2º turno não lembrou o 1º.
- Modo "non-thinking" do dsh: não existe chave no schema do dsh 2026-12.
- Amostra nova de tool_call do dsh: conta sem saldo (402); o parser atual do dsh é mantido.

## Bloqueios
(vazio)

## Resultado
Status: concluído
Turnos: 34 de 40
Correções por onda: Onda 0: 0, Onda 1: 1, Onda 2: 2, Onda 3: 2, Onda 4: 2, Onda 5: 1
Tarefas que precisaram de correção: T5 (sonnet/high): teste antigo de argv sem `--ephemeral`; T3 (sonnet/medium): dsh responde in-place, teste de rota sem fake sem mudanças; T2 (sonnet/medium): raw string interpolada com chaves insuficientes; T9 (sonnet/high): `\n` virou quebra de linha real em literais; T11 (sonnet/high): install do teste não idempotente; T7 (sonnet/medium): custo 0 de assinatura e pico tornaram testes do advisor dependentes de amostragem/relógio; T12 (opus/high): variável duplicada e `\n` literais; T15 (sonnet/medium): método internal usado em teste; T17 (sonnet/high): 8 testes liam estado na resposta 202; T19 (sonnet/high): raw string interpolada; T21 (sonnet/medium): teste de defaults da Onda 0
Tarefas bloqueadas: nenhuma
Observações: T12, T13 e T16 bateram no limite de 40 turnos do executor e foram retomadas; tarefas desse porte pedem divisão. Erros recorrentes de escrita de literal (`\n`, raw string `$$`) sugerem incluir esse aviso no prompt do executor.
