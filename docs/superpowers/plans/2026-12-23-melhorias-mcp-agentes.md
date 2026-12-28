# Plano de Implementação — Capataz como Executor para Agentes Externos (MCP, Assertividade, Velocidade e Conexão)

## Situação em 28/12/2026

- Feito: fases 1 a 5 (`8ce30f12`): progresso e cancelamento no `McpServer`, `CallerPlan`, `capataz_job_activity`/`artifacts`/`ask_caller`,
- `IsOverlayCompileMismatch`, login expirado, `LinkDirectories`, sessão viva no `ClaudeWorker`, `plugins/capataz-antigravity`.
- Fase 6: rodada registrada em `docs/B4-mcp/relatorio.md`, uma execução por caso. A meta de ser mais rápido que o agente sozinho NÃO foi atingida.
- Falta (medição): repetir a comparação de velocidade; chamadas MCP por job no uso por agente: não confirmado.

## Contexto

Nos experimentos registrados em `docs/B3-velocidade/relatorio.md`, `docs/B3-velocidade/rodada-v3.md` e `docs/B3-velocidade/linha-de-base-v3.md`, o uso do Capataz por agentes externos (*Claude Code + Capataz*) ficou entre 1,3× e 4× mais lento que *Claude Code sozinho* e exigiu contorno manual de falhas. A base técnica já é sólida (`McpJobView`, diff em dois passos, deduplicação idempotente, bloqueio de recursão via `ProcessAncestry`, `capataz_create_batch` / `capataz_wait_all` e pools de processos quentes), mas ainda há gargalos claros em:

- **Assertividade:** duplicação de prompt em `skipPlan: true`, ausência de contrato/plano estruturado fornecido pelo chamador, escalação implícita para o Lead interno em jobs MCP, falta de `includeUncommitted` no MCP, falso positivo do `TestGuard` em refatorações de assinatura (`CS7036`) e login expirado de CLI não classificado.
- **Velocidade:** round-trips extras entre `capataz_wait_job` / `capataz_wait_all` e `capataz_diff_job` / `capataz_get_job`, timeout fixo de 30 s em `capataz_sync_base`, cópia arquivo a arquivo de `node_modules` em Windows (p50 de **74,9 s**, máx 118 s) e ausência de `ClaudeLiveSessions` em tarefas de código.
- **Conexão:** o `McpServer` descarta eventos SSE e notificações (`notifications/cancelled`), não emite progresso/heartbeat, trava até 300 s em `approval.requested`, não expõe atividade ao vivo nem artefatos, e não possui canal bidirecional Worker → Capataz → Chamador.

## Premissas e Restrições Globais

- **Retrocompatibilidade:** preservar compatibilidade de eventos, API HTTP e protocolo MCP (`2024-11-05` e `2025-06-18`).
- **Direção de dependências:** respeitar os limites verificados por `ArchitectureTests`.
- **Evolução de eventos e contratos:** novos campos entram sempre opcionais no fim de records e payloads de eventos.
- **Novas opções de configuração:** cobrir `Options/`, `CapatazOptions`, `ConfigSchema.cs`, `src/Capataz.Web/src/settings/meta/{,en/}` e `docs/config.md`.
- **i18n:** todo texto visível em `pt` e `en` (`Capataz.Client/I18n` e `Capataz.Web/src/i18n`).
- **Testes:** testes unitários rápidos com fakes; testes com git/processos reais marcados com `[Trait("Category", "Slow")]`.

---

## Fase 1 — Protocolo MCP Vivo, Sem Round-Trips Extras e Sem Travamentos

**Objetivo:** eliminar turnos de LLM desperdiçados, evitar timeouts de inatividade em clientes MCP e impedir travamentos em aprovações ou sincronizações.

### Tarefa 1.1 — Enriquecer retornos de `capataz_wait_job` / `capataz_wait_all` e corrigir timeout de `capataz_sync_base`
- **Arquivos:** `src/Capataz.Cli/McpServer.cs`, `src/Capataz.Cli/McpJobView.cs`, `src/Capataz.Cli/McpTools.cs`, `src/Capataz.Cli/CapatazClient.cs`, `tests/Capataz.Tests/McpServerTests.cs`, `tests/Capataz.Tests/McpToolContractTests.cs`.
- **Mudanças:**
  - Em `McpServer.ToolWaitJobAsync`, incluir `diffStat` (via `StatOfAsync`) quando `job.IsTerminal && job.IntegrationBranch is not null` (controlável por parâmetro opcional `includeStat`, default `true`), eliminando a chamada extra `capataz_diff_job(stat: true)`.
  - Em `McpJobView.Waited` (usado por `capataz_wait_all`), incluir `Reason` (truncado em `MaxReason`), `FailureKind`, `FailureCategory`, `EscalatedTo`, `WaitingApproval` (quando `true`), `PendingApprovals` (quando `WaitingApproval`) e `LastTestOutput` (últimas 30 linhas quando `Failed`).
  - Em `CapatazClient.SyncBaseAsync`, substituir o `CallTimeout` fixo de 30 s por um timeout configurável (`timeoutSeconds`, default 300 s, máx 3600 s — alinhado a `McpTools.DefaultWaitSeconds`) ou iniciar `POST /jobs/{id}/sync-base` (202) e aguardar evento SSE `job.synced`.

### Tarefa 1.2 — Streaming de progresso (`notifications/progress` + `logging`), cancelamento (`notifications/cancelled`) e wakeup em `approval.requested`
- **Arquivos:** `src/Capataz.Cli/McpServer.cs`, `src/Capataz.Cli/CapatazClient.cs`, `tests/Capataz.Tests/McpServerTests.cs`, `tests/Capataz.Tests/McpConcurrencyTests.cs`.
- **Mudanças:**
  - Em `McpServer.Initialize`, anunciar `capabilities = new { tools = new { }, logging = new { } }`.
  - Em `McpServer.RunAsync` / `DispatchAsync`, rastrear chamadas em andamento num `ConcurrentDictionary<string, CancellationTokenSource>` indexado pelo `id` JSON-RPC; ao receber `method == "notifications/cancelled"` (com `params.requestId`), cancelar o CTS correspondente (em vez de descartar todas as notificações em `if (!hasId) return null`).
  - Ler `params._meta.progressToken` em `tools/call` e encaminhar callback de eventos SSE para `CapatazClient.WaitJobAsync`.
  - Emitir `notifications/progress` (quando houver `progressToken`) e `notifications/message` (quando cliente suportar) usando o mesmo `writeLock` do `McpServer`, com marcos imediatos (`plan.created`, `subtask.scheduled`, `worker.started`, `verification.started`, `repair.started`, `approval.requested`) e heartbeat a cada 15 s enquanto houver atividade (resetando timeouts de inatividade de Claude Code, Antigravity e Cursor).
  - Em `CapatazClient.WaitJobAsync`, adicionar `stopOnApproval = true` (e `onEvent`): ao chegar `approval.requested` no SSE, interromper a espera e retornar imediatamente o `JobState` com `WaitingApproval = true` e `PendingApprovals`, evitando travar 300 s até o timeout.

### Tarefa 1.3 — Expor `includeUncommitted` e política de `escalateOnFailure` para MCP
- **Arquivos:** `src/Capataz.Cli/McpTools.cs`, `src/Capataz.Cli/McpServer.cs`, `src/Capataz.Core/Jobs/JobService/JobPreparer.cs`, `plugins/capataz/skills/delegate-to-capataz/SKILL.md`, `plugins/capataz-codex/skills/delegate-to-capataz/SKILL.md`, `tests/Capataz.Tests/McpServerTests.cs`, `tests/Capataz.Tests/SkipPlanTests.cs`.
- **Mudanças:**
  - Expor `includeUncommitted` (boolean) e `escalateOnFailure` (boolean) em `capataz_create_job` e propagar em `McpServer.CreateJobAsync` para `CreateJobRequest`.
  - Em `JobPreparer.PrepareAsync`, quando `validated.Origin?.Channel == JobOrigin.Mcp && request.SkipPlan == true && request.EscalateOnFailure is null`, definir `escalateOnFailure = false` (não escalar automaticamente para o Lead interno sem pedido do chamador).
  - Atualizar `McpTools.Instructions` e as skills `delegate-to-capataz` refletindo `includeUncommitted` e o retorno imediato em falhas/aprovações.

- **Verificação da Fase 1:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~McpServerTests|McpToolContractTests|McpConcurrencyTests|SkipPlanTests"` + validação de que `capataz_wait_job` emite progresso e acorda em < 1 s em `approval.requested`.

---

## Fase 2 — Modo Executor Estruturado e Plano Fornecido pelo Chamador

**Objetivo:** evitar "inversão de inteligência" (agente forte delegando planejamento a um Lead interno mais fraco ou sem cota) e melhorar a qualidade do contexto entregue ao worker.

### Tarefa 2.1 — Eliminar duplicação de prompt e priorizar arquivos citados no `skipPlan: true`
- **Arquivos:** `src/Capataz.Core/Jobs/SubtaskPrompt.cs`, `src/Capataz.Core/Jobs/JobRunner/JobPlanner.cs`, `src/Capataz.Core/Jobs/ContextPacket.cs`, `tests/Capataz.Tests/SkipPlanTests.cs`, `tests/Capataz.Tests/ContextPacketTests.cs` (novo se não existir).
- **Mudanças:**
  - Em `SubtaskPrompt.Build`, quando `request.WholeJob == true` e `s.Description.Trim() == request.JobPrompt.Trim()`, não duplicar o prompt em `## Overall job (context only)` e `## Your subtask`; emitir uma única seção clara com o pedido.
  - Em `JobPlanner.ContextFilesAsync`, extrair primeiro os caminhos citados explicitamente no prompt (`ReferencedFilesReader`) e depois complementar com `LexicalPrefetch.RankAsync`, sempre garantindo que a leitura do `ContextPacket` ocorra no `job.BaseCommit` (`ContextPacket.GitReader`).

### Tarefa 2.2 — Contrato estruturado (`files`, `contextFiles`, `decisions`, `acceptance`) e DAG `plan` no `CreateJobRequest` / MCP
- **Arquivos:** `src/Capataz.Core/Contracts/JobContracts.cs`, `src/Capataz.Core/Events/JobEvents.cs`, `src/Capataz.Core/Jobs/JobService/JobRequestValidator.cs`, `src/Capataz.Core/Jobs/JobService/JobPreparer.cs`, `src/Capataz.Core/Jobs/JobRunner/JobPlanner.cs`, `src/Capataz.Cli/McpTools.cs`, `src/Capataz.Cli/McpServer.cs`, `tests/Capataz.Tests/CallerPlanTests.cs` (novo), `tests/Capataz.Tests/McpToolContractTests.cs`.
- **Mudanças:**
  - Adicionar em `CreateJobRequest` (campos opcionais no fim): `IReadOnlyList<string>? Files = null`, `IReadOnlyList<string>? ContextFiles = null`, `IReadOnlyList<string>? Decisions = null`, `string? Acceptance = null`, `CallerPlanRequest? Plan = null` (onde cada subtarefa declara `Id`, `Title`, `Description`, `Files`, `DependsOn`, `Acceptance`, `Worker?`, `VerifyAlone?`, `Decisions?`, `ContextFiles?`).
  - Em `JobRequestValidator`, validar conflitos (`plan` incompatível com `planOnly: true`, `question: true`, `race > 1`), validar caminhos relativos seguros e delegar validação estrutural (ciclos, sobreposição de `files`, workers) ao `PlanValidator`; quando `worker` vier omitido numa subtarefa do `plan`, preencher usando o worker escolhido pelo roteador/seleção.
  - Em `JobPlanner.PlanCoreAsync`:
    - Se `job.CallerPlan` existir, não chamar o Lead interno: gravar `PlanCreated` com `Attempt = 0` (e indicador de origem `caller`) e enviar direto ao `JobScheduler`.
    - No `SyntheticPlan` (`skipPlan: true`), preencher `Files`, `ContextFiles`, `Decisions` e `Acceptance` a partir dos campos estruturados fornecidos pelo chamador.
  - Expor `files`, `contextFiles`, `decisions`, `acceptance` e `plan` em `McpTools.cs` (`capataz_create_job`) e mapear em `McpServer.CreateJobAsync` (e automaticamente em `capataz_create_batch`).

- **Verificação da Fase 2:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~SkipPlanTests|CallerPlanTests|ContextPacket|McpToolContractTests"`.

---

## Fase 3 — Confiabilidade de Verificação e Saúde de Provedores

**Objetivo:** eliminar falsos negativos na verificação e falhas silenciosas de autenticação.

### Tarefa 3.1 — Detectar e classificar sessão/login expirado de CLI (`FailureClassifier` + `ClaudeWorker` + `AdvisorService`)
- **Arquivos:** `src/Capataz.Core/Workers/FailureClass.cs`, `src/Capataz.Core/Workers/ClaudeWorker.cs`, `src/Capataz.Core/Jobs/Advisor.cs`, `src/Capataz.Core/Workers/WorkerHealth.cs`, `src/Capataz.Server/UiEndpoints.cs` (endpoint `GET /ui/workers`), `tests/Capataz.Tests/FailureClassifierTests.cs`, `tests/Capataz.Tests/WorkerHealthTests.cs`.
- **Mudanças:**
  - Incluir em `FailureClassifier.AuthOrBilling`: `"login expired"`, `"run /login"`, `"please login"`, `"session expired"`, `"token expired"`, `"re-authenticate"`.
  - Garantir que `ClaudeWorker` (e `AdvisorService`) ao detectar mensagem de auth/login expirado (mesmo com exit code 0 ou 0 tokens) retorne `FailureReason` explícito com a mensagem real, nunca `no changes`, e acione `IWorkerHealth.RecordFailure` para abrir o circuito imediatamente.
  - Expor no payload de `GET /ui/workers` (consumido por `capataz_workers`) o motivo resumido quando um worker estiver indisponível/circuito aberto (ex.: `unhealthyReason`), para que o chamador MCP saiba imediatamente evitar aquele worker ou orientar o usuário a fazer login.

### Tarefa 3.2 — Evitar falso positivo do `TestGuard` em refatorações legítimas de assinatura
- **Arquivos:** `src/Capataz.Core/Verification/TestGuard.cs`, `src/Capataz.Core/Jobs/JobRunner/TestProtection.cs`, `src/Capataz.Core/Jobs/JobRunner/IntegrationVerifier.cs`, `src/Capataz.Core/Events/JobEvents.cs`, `tests/Capataz.Tests/TestGuardTests.cs`, `tests/Capataz.Tests/VerifierOverlayTests.cs`.
- **Mudanças:**
  - Criar classificador determinístico `TestGuard.IsOverlayCompileMismatch(IReadOnlyList<string> outputTail, IReadOnlyList<string> restorePaths)` reconhecendo erros típicos de compilação/assinatura nos arquivos de teste restaurados (`CS7036`, `CS1501`, `CS1729`, `CS0117`, `CS1061`, `TS2554`, `TS2345`, `TS2339`, `error[E0061]`).
  - Em `IntegrationVerifier.VerifyAsync`: quando `tamper is null`, `overlay is not null` e `mainRun` falhar apenas por `IsOverlayCompileMismatch`, **não descartar `ownRun`**. Aguardar `ownRun`; se passar, executar o `testCommand` completo sem overlay (quando `OwnTestCommand` tiver sido filtrado) e, se passar integralmente, aprovar o commit registrando um `Warning` explícito (e evento/metadado de aviso para `McpJobView` e revisor) indicando que os testes existentes foram atualizados junto à assinatura.
  - Manter bloqueio estrito sempre que `tamper is not null` (`skip-added`, `assert-removed`, `ci-changed`, `lockfile-orphan`) ou quando o erro do overlay for falha de asserção em runtime.

- **Verificação da Fase 3:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~FailureClassifier|WorkerHealth|TestGuard|VerifierOverlay|RepairTestGuard"`.

---

## Fase 4 — Observabilidade ao Vivo, Artefatos e Canal Bidirecional Worker ↔ Chamador

**Objetivo:** fechar o loop de colaboração em tempo real entre quem chamou o Capataz e os workers em execução.

### Tarefa 4.1 — Expor `capataz_job_activity` e `capataz_job_artifacts` no MCP
- **Arquivos:** `src/Capataz.Cli/CapatazClient.cs`, `src/Capataz.Cli/McpTools.cs`, `src/Capataz.Cli/McpServer.cs`, `src/Capataz.Cli/McpJobView.cs`, `tests/Capataz.Tests/McpServerTests.cs`, `tests/Capataz.Tests/McpToolContractTests.cs`.
- **Mudanças:**
  - Adicionar em `CapatazClient`: `GetJobActivityAsync(string jobId, CancellationToken ct)` consumindo `GET /jobs/{id}/activity` (e `ReadArtifactTextAsync` para artefatos textuais com teto de 32 KB).
  - Adicionar tool `capataz_job_activity(jobId, subtaskId?, sinceSeq?, limit?)` (`Effect.Read`, restrita a chamadores externos — fora de `WorkerTools`) retornando itens compactos (`seq`, `subtaskId`, `worker`, `tool`, `target`, `state`, `error`, `durationMs`).
  - Adicionar tool `capataz_job_artifacts(jobId, artifactId?, saveTo?)` (`Effect.Read` quando lista/lê texto, `Effect.Write` ao salvar arquivo) permitindo ler texto de entregas `general` ou salvar entregas `document`/`motion` sem recorrer ao shell.
  - Em `McpJobView.Job`, quando `!job.IsTerminal`, incluir opcionalmente o último marco/atividade (se disponível) para orientar `capataz_steer_job`.

### Tarefa 4.2 — Canal bidirecional `worker.question` (Worker → Capataz → Chamador MCP) e melhoria do `Advisor`
- **Arquivos:** `src/Capataz.Core/Events/JobEvents.cs`, `src/Capataz.Core/Jobs/JobState.cs`, `src/Capataz.Core/Jobs/JobProjection.cs` (ou onde `JobState` é projetado), novo `src/Capataz.Core/Jobs/WorkerQuestionBroker.cs` (modelado sobre `McpApprovalBroker.cs`), `src/Capataz.Server/JobEndpoints.cs`, `src/Capataz.Core/Orchestration/TaskOrchestrator.cs`, `src/Capataz.Core/Jobs/JobMcp.cs`, `src/Capataz.Core/Jobs/Advisor.cs`, `src/Capataz.Core/Options/` + `ConfigSchema.cs` + `settings/meta/{,en/}`, `src/Capataz.Cli/McpTools.cs`, `src/Capataz.Cli/McpServer.cs`, `src/Capataz.Cli/CapatazClient.cs`, `src/Capataz.Cli/McpJobView.cs`, `tests/Capataz.Tests/WorkerQuestionTests.cs` (novo).
- **Mudanças:**
  - `WorkerQuestionBroker`: registra pergunta pendente (`worker.question.asked`), bloqueia o worker até resposta ou timeout configurável (default 5 min), ajusta `StuckDetector.MaxIdleSeconds` durante a espera (mesmo padrão de `McpApprovalBroker` em `TaskOrchestrator.cs`), e grava `worker.question.answered`.
  - Endpoints: `POST /jobs/{id}/subtasks/{subtaskId}/question` e `POST /jobs/{id}/questions/{questionId}/reply`.
  - MCP:
    - Para workers (`insideWorker == true`): `capataz_ask_caller(jobId, subtaskId, question, options?)`.
    - Para chamadores externos: `capataz_reply_question(jobId, questionId, answer)`.
    - `WaitJobAsync` acorda imediatamente em `worker.question.asked`; `McpJobView` expõe `WaitingInput`, `PendingQuestions` e `NextStep` direcionando para `capataz_reply_question`.
  - Em `JobMcp.ToolsAsync`: opção `Capataz:Workers:InjectCapatazMcp` para injetar automaticamente `capataz mcp` (em modo restrito `insideWorker`, sem risco de recursão) em workers de `code` que suportam MCP, garantindo acesso consistente a `capataz_ask_caller`, `capataz_ask_advisor` e `capataz_recall`.
  - Em `AdvisorService.AskAsync`: quando a worktree da subtarefa existir em disco (`paths.TaskWorktree(subtask.TaskId)`), usá-la como `WorkingDirectory` (read-only) em vez de `state.RepoPath`, para que o Advisor veja as alterações correntes do worker.

- **Verificação da Fase 4:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~WorkerQuestion|McpServerTests|JobMcpTests|Advisor"` + teste fim a fim (fake worker pergunta → `capataz_wait_job` acorda → chamador responde → worker conclui).

---

## Fase 5 — Velocidade de Workers no Windows, Sessões Vivas em Código e Ecossistema Multi-Agente

**Objetivo:** cortar latência fria de worktrees e workers e dar suporte de primeira classe a Antigravity, Claude Code e Codex.

### Tarefa 5.1 — Acelerar `copyDirectories` (`node_modules`) no Windows sem CoW
- **Arquivos:** `src/Capataz.Core/Config/RepoConfig.cs`, `src/Capataz.Core/Git/WorktreeSetup.cs`, `src/Capataz.Core/Git/WorktreeManager.cs`, `src/Capataz.Core/Orchestration/TaskOrchestrator.cs`, `src/Capataz.Core/Verification/DependencySync.cs`, `tests/Capataz.Tests/WorktreeSetupTests.cs`.
- **Mudanças:**
  - Adicionar `linkDirectories` opcional em `.capataz.json` (e estratégia automática de NTFS junction / symlink de diretório quando `CowCloner` não tem CoW nativo e o diretório é `node_modules` em uma tarefa que não toca `package.json`/lockfile).
  - **Guarda crítica de segurança:** antes de `DependencySync` modificar pacotes na worktree, substituir a junction por cópia isolada; em `WorktreeManager.RemoveWorktreeAsync` / `DeleteDirectoryAsync`, detectar `FileAttributes.ReparsePoint` e remover apenas o link (`Directory.Delete(path, recursive: false)`) **sem nunca recursar nem apagar arquivos do repositório principal**.

### Tarefa 5.2 — Sessões vivas e steering *in-session* para `ClaudeWorker` em tarefas de código
- **Arquivos:** `src/Capataz.Core/Workers/ClaudeWorker.cs`, `src/Capataz.Core/Workers/ClaudeLiveSessions.cs`, `src/Capataz.Core/Workers/WorkerSteering.cs`, `tests/Capataz.Tests/ClaudeLiveSessionsTests.cs`, `tests/Capataz.Tests/SteerTests.cs`.
- **Mudanças:**
  - Estender `ClaudeWorker.UsesLiveSession` para suportar `ChatMode == false` quando `KeepSession == true` (usado em `WarmAttempts` e em execuções com `Steering`), mantendo `workingDirectory` no `LiveFingerprint` e descartando o processo quando a worktree é removida (`ForgetSession`).
  - Conectar `WorkerSteering` ao `ClaudeLiveProcess` (chamando `steering.Accept(SteerMethods.SessionCancel)` ou novo método dedicado) para que `capataz_steer_job` corrija o curso do `ClaudeWorker` sem `SteerMethods.Restart` (evitando cold start e perda de cache).

### Tarefa 5.3 — Identidade multi-agente, empacotamento Antigravity e documentação
- **Arquivos:** `src/Capataz.Cli/McpServer.cs`, `.agents/plugins/marketplace.json`, novo `plugins/capataz-antigravity/` (ou extensão do manifesto existente com skill `delegate-to-capataz` atualizada), `plugins/capataz/skills/delegate-to-capataz/SKILL.md`, `plugins/capataz-codex/skills/delegate-to-capataz/SKILL.md`, `docs/api.md`, `docs/orchestration.md`, `docs/config.md`, `Capataz.Client/I18n/*.json`, `Capataz.Web/src/i18n/*`.
- **Mudanças:**
  - Em `McpServer`, detectar session ID de `CLAUDE_CODE_SESSION_ID`, `ANTIGRAVITY_SESSION_ID`, `CODEX_SESSION_ID`, `CAPATAZ_MCP_SESSION_ID` e usar um UUID estável por conexão MCP como fallback.
  - Empacotar plugin/skill para Antigravity ensinando o fluxo v4 (modo executor estruturado, `includeUncommitted`, `capataz_job_activity` + `capataz_steer_job`, `capataz_reply_question`, `capataz_create_batch` + `capataz_wait_all`).
  - Atualizar documentação e traduções `pt`/`en`.

- **Verificação da Fase 5:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~WorktreeSetup|ClaudeLiveSessions|SteerTests|ArchitectureTests"` e suíte completa `dotnet test tests/Capataz.Tests`.

---

## Fase 6 — Validação Experimental (Rodada B4) e Critérios de Aceite

Comparar contra a linha de base de `docs/B3-velocidade/relatorio.md` e `docs/B3-velocidade/linha-de-base-v3.md`:

| Métrica | Linha de Base (B3) | Meta (B4) |
|---|---|---|
| Chamadas MCP por job concluído | ~5 | ~3 |
| `worktree.setup` em Windows (`node_modules`) | 74,9 s (p50) | < 3 s |
| Wakeup em aprovação / pergunta | 300 s (timeout) | < 2 s |
| Timeouts de inatividade MCP em jobs > 5 min | Recorrente | 0 |
| Falsos positivos de `TestGuard` em mudança de assinatura | `CS7036` → 15 min repair | 0 |
| Latência *Agente + Capataz* em tarefas paralelas | > *Agente sozinho* | < *Agente sozinho* |

### Riscos e Mitigações

- **Remoção insegura de NTFS junctions:** sempre checar `FileAttributes.ReparsePoint` e remover com `Directory.Delete(path, recursive: false)` antes de qualquer limpeza recursiva; cobrir com teste unitário que verifica integridade do diretório de origem.
- **Clientes MCP sem suporte a `progressToken`:** só emitir `notifications/progress` quando `params._meta.progressToken` estiver presente; usar `notifications/message` apenas quando apropriado e manter fallback silencioso para clientes mais simples.
- **Deadlock ou espera longa em `worker.question`:** aplicar timeout configurável no `WorkerQuestionBroker` (default 5 min), estender `StuckDetector.MaxIdleSeconds` apenas enquanto houver pergunta ativa e devolver orientação clara ao worker se o chamador não responder a tempo.
