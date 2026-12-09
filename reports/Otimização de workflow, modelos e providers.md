# Otimização de workflow, modelos e providers no Capataz

Data: 08/12/2026.

> Consolidação da auditoria técnica do código-fonte (até o commit `be9cab7` de 08/12/2026) com pesquisa externa (*deep search*) sobre as capacidades atuais dos CLIs e protocolos integrados (`claude`, `codex`, `dsh`, `agy` e ACP) e padrões de orquestradores/gateways modernos.

---

## Resumo Executivo

O Capataz já possui uma base arquitetural sólida: log de eventos *append-only* em SQLite com projeção determinística (`JobProjection`), isolamento em git worktrees com verificação independente pelo backend, *circuit breaker* de 3 estados com janela deslizante, Thompson Sampling hierárquico (`BanditSelector`) com avaliação *off-policy* (`OffPolicy`), corrida entre famílias (`--race`), checagem de reprodução (`--repro`), revisor *cross-model* (`DiffCritic`), servidor MCP e Web UI multi-pane.

Entretanto, o cruzamento do código atual com a pesquisa de engenharia aponta **quatro alavancas imediatas** onde o sistema perde fluidez, queima cota/tempo à toa ou neutraliza mecanismos que já foram implementados:

1. **Corrigir desconexões silenciosas:** o detector de loops (`StuckDetector`) e a telemetria de atividade ao vivo (`worker.activity`) estão 100% cegos para `codex`, `claude` e `antigravity`; o `BanditSelector` penaliza o `codex` (assinatura) com custo equivalente em dólar; a inferência de `ModelFamily` ignora modelos configurados em `CommandWorker` (como Sonnet dentro do `agy`); e o `CommandWorker` devolve 40 linhas de JSON NDJSON bruto do `agy` como resposta final.
2. **Eliminar bloqueios seriais e *churn* de worktrees:** `POST /jobs` bloqueia sincronamente em cadeia antes de retornar `202 Accepted`; cada job cria e apaga de **4 a 7 worktrees do zero**, rodando `npm ci` e `dotnet build` frios em série; e há verificações inteiras duplicadas após reparo e após o vencedor do `--race`.
3. **Alinhar prompts e flags ao KV/Prefix Caching e streaming dos provedores:** `LeadPrompt` e `SubtaskPrompt` colocam blocos dinâmicos (cotas/pergunta) antes de blocos estáticos (`RepoMap`), invalidando prefixos; `ClaudeLead` e `ClaudeWorker` ainda rodam em `--output-format json` em vez de `stream-json --verbose`; e instruções de concisão do Lead só são ativadas quando `AllowedWorkers` é exclusivamente `["dsh"]`.
4. **Adotar processos quentes (*warm daemons*) e providers de 1ª classe:** o Capataz já fala JSON-RPC com `codex app-server` (só para ler cota) e já tem `AcpWorker`, mas ainda paga cold-start de ~1 GB por tarefa em toda execução em vez de manter sessões/processos persistentes e tornar `Antigravity` e `Dsh` configuráveis por modelo e horário de pico.

---

## 1. Bugs silenciosos e desconexões que sabotam modelos, roteamento e verificação

Antes de adicionar novas camadas, corrigir estas 10 falhas no código atual entrega ganho imediato de assertividade, estabilidade e economia:

| # | Problema observado | Evidência exata no código | Impacto prático | Correção recomendada |
| :--- | :--- | :--- | :--- | :--- |
| **1** | **`StuckDetector` e `worker.activity` cegos fora do `dsh`** | [WorkerActivityParser.cs](../src/Capataz.Core/Workers/WorkerActivityParser.cs#L13-L50)<br>[TaskOrchestrator.cs](../src/Capataz.Core/Orchestration/TaskOrchestrator.cs#L154-L162) | `WorkerActivityParser.Feed` só reconhece `{"type":"tool_call"}` (`dsh` e `AcpWorker`). No `TaskOrchestrator`, linhas JSON não reconhecidas também pulam o `detector?.FeedLine` (`!line.Text.TrimStart().StartsWith('{')`). `codex`, `claude` e `agy` nunca disparam loop `A→A` ou ping-pong `A↔B` nem mostram progresso ao vivo. | Estender `WorkerActivityParser` para eventos `item.started` (`command_execution`/`file_change`) do Codex, `tool_use` do `claude` (`stream-json`) e `step_update` do `agy` (`stream-json`). |
| **2** | **`BanditSelector` penaliza `codex` com custo de assinatura** | [CodexWorker.cs](../src/Capataz.Core/Workers/CodexWorker.cs#L153-L166)<br>[ArmStats.cs](../src/Capataz.Core/Stats/ArmStats.cs#L65-L81)<br>[BanditSelector.cs](../src/Capataz.Core/Jobs/BanditSelector.cs#L63-L65)<br>[BanditSelector.cs](../src/Capataz.Core/Jobs/BanditSelector.cs#L165) | `CodexWorker` grava `EstimatedCostUsd` (~US\$ 0,30–1,10 equivalente de API), enquanto `agy` grava `null` (`0`) e `dsh` ~US\$ 0,03. O bandit aplica `LambdaPerUsd * MeanCostUsd` (`1.5 * 0.50 = -0.75` sobre amostra Beta em `[0,1]`) sem checar `WorkerBilling`, quase zerando a chance do `codex` sair do `ExploreFloor`. | Em `BanditAdvisor`, zerar `EstimatedCostUsd` para braços com `WorkerBilling.Subscription`, deixando apenas `QuotaPressure` e `MuPerSec` penalizarem assinaturas. |
| **3** | **`ModelFamily` quebrada para `CommandWorker` e no `--race`** | [WorkerCatalog.cs](../src/Capataz.Core/Workers/WorkerCatalog.cs#L75-L100)<br>[ModelPolicy.cs](../src/Capataz.Core/Jobs/ModelPolicy.cs#L254)<br>[JobRunner.cs](../src/Capataz.Core/Jobs/JobRunner.cs#L162)<br>[JobRunner.cs](../src/Capataz.Core/Jobs/JobRunner.cs#L678)<br>[RaceArbiter.cs](../src/Capataz.Core/Jobs/RaceArbiter.cs#L164) | `WorkerDefaults.Resolve` não infere `ModelFamily` a partir de `Command.Model` (e todos chamam `ModelFamilies.Of(entry, null)`), fazendo `agy` com Sonnet ter família `"antigravity"` em vez de `"anthropic"`. Além disso, `RaceArbiter.ReviewAsync` passa o literal `"race"` como `ExecutedWorker` para `DiffCritic.ReviewAsync`, anulando a escolha cross-family do crítico. | Inferir `ModelFamily` de `o.Command?.Model` no `WorkerDefaults.Resolve` quando `o.ModelFamily` for nulo; passar `c.Worker` em `RaceArbiter.ReviewAsync`. |
| **4** | **`CommandWorker` devolve JSON bruto do `agy` e força `EditOnly` em perguntas** | [CommandWorker.cs](../src/Capataz.Core/Workers/CommandWorker.cs#L69)<br>[CommandWorker.cs](../src/Capataz.Core/Workers/CommandWorker.cs#L120) | `CommandWorker` usa as últimas 40 linhas brutas de stdout como `FinalMessage`: com `--output-format stream-json`, envia 40 linhas NDJSON brutas para a UI e para o contexto de continuações (`Conversation`). Também aplica `EnsureEditOnly(prompt)` mesmo quando o prompt é read-only (`Question`). | Extrair o texto limpo do evento `result`/`assistant` quando a saída for `stream-json` do `agy`; respeitar `WorkerPrompts.IsReadOnly(prompt)` antes de aplicar `EnsureEditOnly`. |
| **5** | **`AcpWorker` anuncia `fs` que rejeita, ignora `Model` e `cacheReadTokens`** | [AcpWorker.cs](../src/Capataz.Core/Workers/AcpWorker.cs#L136-L144)<br>[AcpWorker.cs](../src/Capataz.Core/Workers/AcpWorker.cs#L174)<br>[AcpWorker.cs](../src/Capataz.Core/Workers/AcpWorker.cs#L202-L218) | `initialize` declara `fs = { readTextFile = true, writeTextFile = true }`, mas qualquer chamada diferente de `session/request_permission` recebe `-32601 Unsupported client method`. Além disso, `options.Model`/`settings?.Model` nunca são passados e `cacheReadTokens` não entra em `TokenUsage`. | Implementar handlers reais `fs/read_text_file` e `fs/write_text_file` confinados a `realWorkDir` (ou remover a capability), enviar modelo configurado e ler cache tokens no `usage`. |
| **6** | **Suíte de testes executada duas vezes no mesmo commit** | [JobRunner.cs](../src/Capataz.Core/Jobs/JobRunner.cs#L423-L424)<br>[JobRunner.cs](../src/Capataz.Core/Jobs/JobRunner.cs#L535)<br>[RepairEngine.cs](../src/Capataz.Core/Jobs/RepairEngine.cs#L267-L276)<br>[RaceArbiter.cs](../src/Capataz.Core/Jobs/RaceArbiter.cs#L79) | Em `IntegrateAndFinishAsync`, após `RepairEngine` já verificar e aprovar `repair.Commit` com `testCommand`, `JobRunner` roda `verifier.VerifyAsync` novamente no mesmo commit. O mesmo ocorre com o vencedor de `--race`: `RaceArbiter` verifica com `testCommand`, e `FinishRaceAsync` chama `IntegrateAndFinishAsync`, que cria branch de integração e re-executa toda a suíte. | Emitir/reaproveitar o resultado de verificação já obtido sobre o commit exato (`repair.Commit` ou `winner.Commit`), pulando a segunda rodada redundante. |
| **7** | **`RepairEngine` pula `WorktreeSetup`, modelo/esforço, `TaskQueue` e streaming** | [RepairEngine.cs](../src/Capataz.Core/Jobs/RepairEngine.cs#L183-L211)<br>[RepairEngine.cs](../src/Capataz.Core/Jobs/RepairEngine.cs#L270) | Ao contrário de `TaskOrchestrator.cs:112-126`, `RepairEngine` nunca roda `WorktreeSetup.RunAsync` (`.capataz.json` `copyFiles`/`setupCommand`); passa `null` para `Model`/`Effort` no `PolicyRequest`; não usa `StuckDetector`; não respeita `MaxConcurrency` da `TaskQueue`; e passa `_ => ValueTask.CompletedTask` para worker e verificador, deixando a UI cega. | Executar `WorktreeSetup` antes do worker de reparo; propagar streaming (`worker.output`, `worker.activity`, `verify.output`) e `StuckDetector`; propagar `AllowedWorkers` reais no `RepairRequest` do `JobScheduler.cs:374`. |
| **8** | **`DirectAnswerer` fura o circuit breaker e falha com auto-save da IDE** | [DirectAnswerer.cs](../src/Capataz.Core/Jobs/DirectAnswerer.cs#L125-L126)<br>[DirectAnswerer.cs](../src/Capataz.Core/Jobs/DirectAnswerer.cs#L148)<br>[DirectAnswerer.cs](../src/Capataz.Core/Jobs/DirectAnswerer.cs#L189-L204)<br>[WorkerCatalog.cs](../src/Capataz.Core/Workers/WorkerCatalog.cs#L171) | `CanAnswerAsync` chama `catalog.EligibleAsync([worker], ...)` (lista de tamanho 1), disparando o fallback que limpa `CircuitOpen`, `Quota` e `Budget` quando `eligible.Count == 0`. E se qualquer arquivo mudar no checkout durante a resposta (ex.: auto-save do editor), `DirectAnswerer` falha com `"o repositório mudou durante a resposta"` e bloqueia failover (`failure != RepoChangedReason`). | Consultar `health.TryAcquire` e `budget` explicitamente em `CanAnswerAsync` (como faz `JobScheduler.IsCircuitOpen`); quando `RepoChangedReason` ocorrer, fazer failover automático para `SharedWorktreePool`. |
| **9** | **`DiffCritic` deixa etapa travada na UI e ignora saúde/orçamento** | [JobRunner.cs](../src/Capataz.Core/Jobs/JobRunner.cs#L679-L683)<br>[DiffCritic.cs](../src/Capataz.Core/Jobs/DiffCritic.cs#L293)<br>[ClaudeRouter.cs](../src/Capataz.Core/Jobs/ClaudeRouter.cs#L213) | Se `critic.ReviewAsync` retornar `null` (CLI ausente, timeout, erro de JSON), `CriticStarted` fica sem `CriticFinished` — na Web UI (`derive.ts:164-169`), o passo `"revisão"` fica preso em `'run'` para sempre. Além disso, `DiffCritic` não consulta `IWorkerHealth`/`IBudgetGuard`, não grava tokens/custo e instancia `new ModelPrice()` hardcoded em `RunDshAsync` (mesmo caso em `ClaudeRouter.RunDshFallbackAsync`). | Sempre emitir `CriticFinished` (com status de falha/ignorado quando `null`); checar `IWorkerHealth` e `IBudgetGuard` em `ChooseProvider`; usar `options.Value.Dsh.Price` e registrar tokens/custo. |
| **10** | **Re-leituras O(N) do banco e filtro de candidatos restrito no `ModelPolicy`** | [ModelPolicy.cs](../src/Capataz.Core/Jobs/ModelPolicy.cs#L234)<br>[ModelPolicy.cs](../src/Capataz.Core/Jobs/ModelPolicy.cs#L304-L323)<br>[JobScheduler.cs](../src/Capataz.Core/Jobs/JobScheduler.cs#L374) | `JobDecisionAsync` e `JobPromptTokensAsync` releem todo o stream do job a cada chamada de política, e `JobScheduler.RepairAsync` envia `AllowedWorkers = []` no `RepairRequest`, fazendo `PickCrossModelAsync` ignorar restrições do usuário ou expandir fora do esperado. | Ler apenas o primeiro evento (`seq == 1` ou cachear `JobCreated` por `jobId`); preencher `AllowedWorkers` reais em `JobScheduler.RepairAsync`. |

---

## 2. Fluidez do workflow: latência, worktrees, concorrência e UX

### Diagrama comparativo: gargalos atuais vs. fluxo fluido

```mermaid
flowchart LR
    subgraph Hoje["Hoje (bloqueios seriais e worktrees frias)"]
        A1["POST /jobs<br/>(bloqueia em série: conv +<br/>ls-remote + gh + Haiku CLI)"] --> A2["Lead<br/>(worktree nova +<br/>sem streaming)"]
        A2 --> A3["Subtasks<br/>(ordem do plano +<br/>verify fria c/ npm ci)"]
        A3 --> A4["Integração + Verify<br/>+ Repro -> Critic<br/>(tudo serial)"]
    end

    subgraph Alvo["Alvo (fluidez máxima)"]
        B1["POST /jobs -> 202 imediato<br/>(estado preparing)"] --> B2["Task.WhenAll:<br/>conv + remote + issues +<br/>roteamento híbrido/bandit"]
        B2 --> B3["Lead<br/>(SharedWorktreePool +<br/>stream-json + cache estável)"]
        B3 --> B4["Subtasks (caminho crítico)<br/>+ Pool quente de verify<br/>(deps/artifacts por slot)"]
        B4 --> B5["Integração fast-path<br/>+ Task.WhenAll(Repro, Critic)<br/>+ SSE completo"]
    end
```

### 2.1 Entrada assíncrona (`POST /jobs` sem bloqueio)
- **Situação atual:** Em [JobService.cs](../src/Capataz.Core/Jobs/JobService.cs#L195-L296), a criação do job executa **sequencialmente** na thread HTTP antes de persistir `job.created` e retornar `202`:
  1. `ConversationBuilder.BuildAsync` (`:195-196`, que anda até 50 jobs ancestrais em [Conversation.cs](../src/Capataz.Core/Jobs/Conversation.cs#L28-L43) — e depois [JobRunner.cs](../src/Capataz.Core/Jobs/JobRunner.cs#L73-L74) **reconstrói tudo de novo**!).
  2. `remote.CheckAsync` (`:198`, até 6 processos git + `git ls-remote` até 5 s em [RemoteChecker.cs](../src/Capataz.Core/Git/RemoteChecker.cs#L42-L83) — sendo que CLI e Web UI já haviam checado logo antes).
  3. `issueReader.ReadAsync` (`:205`, até 10 chamadas `gh issue view`).
  4. `catalog.EligibleAsync` chamado **3 vezes** (`:255`, `:278`/`:283`, `:431`).
  5. `router.DecideAsync` (`:287-295`, spawn frio do `claude -p --model haiku`).
- **Otimização:** validar na thread HTTP apenas `repoPath`, `baseRef` e `continuesFrom`, persistir `job.created` e devolver `202` em <50 ms. Mover preparação + roteamento para o início do `JobRunner` executando `Conversation`, `RemoteChecker`, `IssueReader` e `RouteSignals` em `Task.WhenAll`, emitindo um evento `job.routed` quando a decisão fechar.

### 2.2 Eliminar *churn* de worktrees e compilações frias
Hoje um único job com testes, repro e crítico cria e destrói **4 a 7 worktrees do zero**, com impacto severo em Windows/NTFS (onde [WorktreeManager.DeleteDirectoryAsync](../src/Capataz.Core/Git/WorktreeManager.cs#L154-L173) percorre cada arquivo de `node_modules` ajustando atributos e `RemoveWorktreeAsync` roda `git worktree prune` global a cada teardown):

1. **Pool quente de verificação por repositório ([Verifier.cs](../src/Capataz.Core/Verification/Verifier.cs#L55-L140)):**
   - Em vez de criar e apagar `verify/{taskId}` a cada verificação, manter `N = MaxConcurrentVerifications` diretórios persistentes por repositório (`verify-pool/{repoHash}/{slot}`).
   - Ao adquirir um slot: rodar `git checkout --force --detach <commit>` + `git clean -fdx -e node_modules -e obj -e bin`.
   - Em [DependencyInstall.cs](../src/Capataz.Core/Verification/DependencyInstall.cs#L17-L64), salvar o SHA-256 dos lockfiles no slot e só rodar `npm ci` / `pnpm install` / `yarn install` quando o lockfile mudar; além disso, paralelizar instalações em subpastas independentes.
   - Para .NET, configurar `ArtifactsPath` dedicado por slot (build incremental dentro do slot sem colisão entre slots concorrentes) e respeitar `WorktreeSetup` também no reaproveitamento.
   - Liberar `_gate` (`Verifier.cs:58-66`) **antes** de limpezas pesadas de disco para não prender outras verificações esperando I/O de remoção.
2. **Reusar `SharedWorktreePool` no planejamento ([JobRunner.cs](../src/Capataz.Core/Jobs/JobRunner.cs#L311-L337)):**
   - [SharedWorktreePool.cs](../src/Capataz.Core/Git/SharedWorktreePool.cs#L31-L63) hoje só atende perguntas em `TaskOrchestrator`. O Lead também é estritamente read-only e pode adquirir o pool compartilhado (e só cair para checkout avulso se o pool estiver ocupado).
3. **Fast-path de integração para 1 subtarefa ([JobIntegrator.cs](../src/Capataz.Core/Jobs/JobIntegrator.cs#L39-L63)):**
   - Quando `ordered.Count == 1`, criar a branch `integration` diretamente apontando para o commit da subtarefa (`git branch -f`) sem abrir worktree nem criar merge commit desnecessário.
4. **Paralelismo interno no `JobRunner` e redução de voltas no `ReproChecker`:**
   - Paralelizar `RepoMapAsync`, `LeadWorkersAsync` e `LeadCheckoutAsync` com `Task.WhenAll` ([JobRunner.cs](../src/Capataz.Core/Jobs/JobRunner.cs#L180-L183)).
   - Paralelizar `CheckReproAsync` e `RunCriticAsync` com `Task.WhenAll` ([JobRunner.cs](../src/Capataz.Core/Jobs/JobRunner.cs#L551-L571)) quando `AutoRepairBlocking` não estiver pendente, pois ambos apenas leem o commit integrado.
   - Em [ReproChecker.cs](../src/Capataz.Core/Jobs/ReproChecker.cs#L40-L51), quando `testCommand` já compila (ex.: `dotnet test`, `cargo test`, `go test`) ou quando `buildCommand` é redundante, pular a verificação separada de `buildCommand` e classificar erro de compilação pelo `CompileErrorPattern` (já presente na linha 58!), eliminando 1 worktree + 1 `DependencyInstall` + 1 compilação fria extras.

### 2.3 Concorrência, prioridades e agendamento por caminho crítico
- **Agendamento por caminho crítico em [JobScheduler.cs](../src/Capataz.Core/Jobs/JobScheduler.cs#L79-L98):** hoje subtarefas prontas entram na fila na ordem do JSON do plano. Ordenar pelo **maior peso/profundidade restante de dependentes no DAG** reduz o *makespan* de planos grandes (como mostrou a nota do M5, onde ~1/3 do tempo vinha de gargalos seriais).
- **Fila com prioridade em [TaskQueue.cs](../src/Capataz.Core/Orchestration/TaskQueue.cs#L15-L27):** trocar o `Channel` FIFO único por 2 níveis de prioridade (`Interactive/Question` na frente de `Batch/Subtask`) para uma pergunta rápida não ficar presa atrás de 6 subtarefas longas.
- **Passar reparos pela fila ou semáforo próprio:** hoje `RepairEngine`, `DirectAnswerer` e `DiffCritic` disparam processos fora da `TaskQueue`, ignorando o limite calculado em `ConcurrencyPlanner` (embora cada worker possa consumir ~1–1,3 GB de RAM).

### 2.4 Paridade de recursos, visibilidade e fluidez na Web UI, CLI e MCP

| Capacidade do Backend | `Capataz.Web` | `InteractiveSession` (`chat`) | `CliRunner` (CLI) | `McpServer` (`capataz mcp`) |
| :--- | :--- | :--- | :--- | :--- |
| **Corrida (`race: 2\|3`)** | Ausente | Ausente | `--race 2\|3` | Ausente |
| **Teste de reprodução (`reproTest`)** | Ausente | Ausente | `--repro` / `--no-repro` | Ausente |
| **Executar plano (`POST /execute`)** | Em `Job.tsx` (falta no `Board.tsx`) | Ausente (`/executar`) | Ausente | Ausente |
| **Merge / Descartar** | Em `Job.tsx` e `Board.tsx` | `/merge`, `/descartar` | Ausente | `merge` sim; `discard` ausente |
| **Cancelar / Retomar** | Sim | `/cancelar` sim; `/retomar` ausente | Sim | Ambos ausentes |
| **Sync Base (`POST /sync-base`)** | Em `Job.tsx` e `/sincronizar` (falta no `Board.tsx`) | Ausente | `capataz sync` | `capataz_sync_base` |
| **Continuação (`continuesFrom`)** | Automática (quebra em alguns casos) | Quebra após `Planned` ([InteractiveSession.cs](../src/Capataz.Cli/InteractiveSession.cs#L421)) | Não exposta no `run` | Ausente no `capataz_create_job` |
| **`model` / `effort` / `forceClaude` / `wait`** | Só `planOnly` | Sem `model`/`effort`/`review` | Suportados no `run` | Ausentes (`capataz_wait_job` ausente) |

Melhorias diretas de fluidez nas interfaces:
1. **Web UI SSE e performance ([store.ts](../src/Capataz.Web/src/store.ts#L262-L271), [store.ts](../src/Capataz.Web/src/store.ts#L357-L389), [store.ts](../src/Capataz.Web/src/store.ts#L949-L957), [JobEndpoints.cs](../src/Capataz.Server/JobEndpoints.cs#L36-L59)):**
   - Adicionar os **7 eventos ausentes** em `TYPES` do `store.ts`: `plan.approved`, `job.escalated`, `race.started`, `race.finished`, `job.repro`, `worktree.setup`, `dependencies.synced` (e adicioná-los também em [LiveRenderer.cs](../src/Capataz.Cli/LiveRenderer.cs#L80-L151)).
   - Não abrir `EventSource` para jobs já terminais; enviar `?lastEventId=` ao reconectar/retomar; pausar o polling de 5 s / 15 s quando `document.hidden === true`.
   - Criar cache em memória de `JobSummary` no servidor (atualizado em `AppendAsync`) para acabar com o `N+1` de `GET /jobs?limit=100` que hoje re-lê e re-dobra 100 streams SQLite a cada 5 s.
   - Persistir `job.merged` e `job.discarded` como eventos duráveis em [JobMerger.cs](../src/Capataz.Core/Jobs/JobMerger.cs) e [JobService.cs](../src/Capataz.Core/Jobs/JobService.cs#L584-L611), eliminando a dessincronização por `localStorage` entre abas/CLI/MCP.
   - Corrigir a fila de mensagens da Web UI (`QueuedPrompt` em `store.ts:186-198,804-813`) para preservar `review`, sobreviver a reloads em `localStorage` e esperar pelo job escalado (`escalatedTo`) em vez de devolver o texto ao rascunho no meio da escalada.
   - Reduzir chamadas em [Composer.tsx](../src/Capataz.Web/src/Composer.tsx#L82-L86) aplicando debounce/cooldown no `onFocus` antes de disparar `GET /ui/remote`.
   - Exibir erros visíveis no [Board.tsx](../src/Capataz.Web/src/Board.tsx#L30-L43) (hoje `discardJob`, `cancelJob` e `resumeJob` usam `.catch(() => {})`) e incluir o orçamento de dinheiro do `dsh` + cooldown do circuit breaker em [Quotas.tsx](../src/Capataz.Web/src/Quotas.tsx#L42-L63).
2. **Edição leve de planos e retomada ampla:**
   - Em [Pane.tsx](../src/Capataz.Web/src/Pane.tsx#L206-L210), permitir ajustar o `worker` por subtarefa ou editar título/descrição antes de `POST /jobs/{id}/execute` sem pagar uma nova chamada inteira do Lead.
   - Estender [JobService.ResumeAsync](../src/Capataz.Core/Jobs/JobService.cs#L626-L629) para aceitar retomada em jobs `needs_human`, `out_of_credit` e `cancelled` (reaproveitando subtarefas já concluídas após o usuário recarregar créditos ou corrigir ambiente).
   - Tornar `POST /jobs/{id}/sync-base` ([JobBaseSyncer.cs](../src/Capataz.Core/Jobs/JobBaseSyncer.cs#L37-L127)) assíncrono com streaming de eventos em vez de segurar uma requisição HTTP por vários minutos.
3. **MCP concorrente e pronto para agentes ([McpServer.cs](../src/Capataz.Cli/McpServer.cs#L15-L29), [CliRunner.cs](../src/Capataz.Cli/CliRunner.cs#L79)):**
   - Chamar `EnsureServerAsync` antes de iniciar `McpServer`; despachar linhas JSON-RPC concorrentemente (protegendo escrita em `output` com lock) para que `capataz_sync_base` não trave `ping` ou `capataz_get_job`; e expor `capataz_wait_job` (escutando SSE no servidor), `continuesFrom`, `race`, `reproTest`, `execute_plan`, `cancel`, `resume` e `discard`.

---

## 3. Otimização profunda por Provider e Modelo (Código + Deep Search)

### 3.1 Alavanca transversal: Prompt Prefix Caching + `RepoMap` semântico
Todos os provedores modernos (`Anthropic`, `OpenAI`, `DeepSeek`, `Gemini`) aplicam KV/Prefix Caching automático do **início** do prompt para o fim. Qualquer dado volátil no começo invalida dezenas de milhares de tokens cacheados.

- **Reordenar [LeadPrompt.cs](../src/Capataz.Core/Jobs/LeadPrompt.cs#L42-L54):** hoje `request.Signals` (cotas que mudam a cada minuto e histórico móvel) é inserido **antes** de `request.RepoMap` (até 12.000 chars estáticos no mesmo commit). A ordem correta é:
  `Regras fixas → RepoMap (estático por commit) → Conversa anterior (só cresce no fim) → Sinais dinâmicos (cotas/histórico) → Pedido atual / Erro anterior`.
- **Reordenar `BuildQuestion` em [SubtaskPrompt.cs](../src/Capataz.Core/Jobs/SubtaskPrompt.cs#L77-L96):** mover `RepoMap` e instruções fixas para antes de `Conversation` e `Question`, preservando o prefixo entre perguntas seguidas na mesma conversa.
- **Estender regras de concisão do Lead para todos os workers:** em [LeadPrompt.cs](../src/Capataz.Core/Jobs/LeadPrompt.cs#L14-L27), as instruções de eficiência (*"batch reads in the same turn, write no text between tool calls, keep descriptions under 900 chars"*) só são incluídas quando `AllowedWorkers` é exclusivamente `["dsh"]`. No padrão `["dsh", "codex"]`, essas regras desaparecem. Aplicá-las a todos os planos reduz turnos e tokens de saída (onde cada turno extra no Lead multiplica latência e consumo de cota).
- **Evoluir [RepoMap.cs](../src/Capataz.Core/Jobs/RepoMap.cs#L21-L72) com outline de símbolos públicos + cache por `(repo, commit)`:** hoje o mapa lista apenas caminhos de arquivo (`git ls-tree`). Extrair assinaturas/declarações públicas (classes, interfaces, records, endpoints, funções exportadas — leve via regex por extensão, sem LLM e cacheado em memória por SHA) evita que o Lead gaste 3–6 turnos apenas lendo arquivos para descobrir nomes de tipos e assinaturas.

### 3.2 Claude (`ClaudeLead`, `ClaudeWorker`, `ClaudeRouter`)
Cruzar [ClaudeLead.cs](../src/Capataz.Core/Jobs/ClaudeLead.cs), [ClaudeWorker.cs](../src/Capataz.Core/Workers/ClaudeWorker.cs), [ClaudeEnvironment.cs](../src/Capataz.Core/Workers/ClaudeEnvironment.cs) e os relatórios internos com a documentação atual do `claude -p`:

1. **Migrar `ClaudeLead` e `ClaudeWorker` de `--output-format json` para `--output-format stream-json --verbose`:**
   - Habilita progresso em tempo real (`tool_use` alimentando `WorkerActivityParser` + `StuckDetector`) em planos e escalonamentos.
   - Captura `rate_limit_event` (`unifiedWindows.five_hour.utilization` e `seven_day.utilization` em fração `0–1`, como apontado em [Cota do lead e velocidade do Capataz.md](Cota%20do%20lead%20e%20velocidade%20do%20Capataz.md)), dando telemetria granular do consumo real por job sem gastar chamadas a `/usage`.
   - Permite separar quanto da saída é `thinking` vs. narração vs. JSON do plano.
2. **Estabilizar o prefixo do Claude Code entre execuções:**
   - Adicionar em `ClaudeEnvironment.Overrides()` variáveis suportadas pelo SDK/CLI para eliminar variações do prompt de sistema entre commits/worktrees: `CLAUDE_CODE_DISABLE_GIT_INSTRUCTIONS=1` e `CLAUDE_CODE_DISABLE_ATTACHMENTS=1`, junto de `--disable-slash-commands` e `--strict-mcp-config`.
   - Tornar `--exclude-dynamic-system-prompt-sections` configurável (`Lead:ExcludeDynamicSections`) para validar em A/B se ajuda ou piora o `cache_read` no diretório do repo.
3. **Resiliência e limites no `ClaudeWorker`:**
   - Adicionar `--fallback-model` (ex.: `opus` → `sonnet`, suportado nativamente em `claude -p` contra sobrecarga 529).
   - Adicionar `ClaudeWorker:MaxTurns` (hoje só existe timeout de 600 s; um agente em loop pode gastar cota por 10 minutos).
   - Definir `AnswersInPlace: true` para `claude` no catálogo (em modo leitura ele já restringe `--tools` a `Read,Glob,Grep`, sem risco de edição).
4. **Tirar o Haiku (`ClaudeRouter`) do caminho crítico:**
   - Hoje `Router:Advisor = "shadow"` obriga **todo pedido** a abrir um subprocesso `claude -p --model haiku` (+2–6 s de latência e +1 chamada da cota diária/semanal do Claude).
   - Após corrigir o cálculo de custo do Codex no `BanditSelector`, promover `Advisor = "hybrid"` (decisões locais determinísticas para alta confiança, chamando Haiku só em ambiguidade) e evoluir para `"bandit"` validado via `OffPolicy` (SNIPS/DR).

### 3.3 OpenAI Codex (`CodexWorker`, `CodexLead`, `CodexUsage`)
1. **Melhorias imediatas no `codex exec` ([CodexWorker.cs](../src/Capataz.Core/Workers/CodexWorker.cs#L98-L154)):**
   - Passar `--ephemeral` (como já faz [CodexLead.cs](../src/Capataz.Core/Jobs/CodexLead.cs#L39)) para não acumular arquivos de sessão em disco.
   - Capturar `stderr` em `ErrorTail` (hoje `CodexWorker` nunca preenche `ErrorTail`, prejudicando o `FailureClassifier`).
   - Popular `Models` no catálogo para `codex` (ex.: variante mini/rápida para perguntas e `DiffCritic`, modelo padrão para edição) e parsear eventos JSONL em `WorkerActivityParser`.
2. **Salto arquitetural — daemon persistente `codex app-server`:**
   - O Capataz **já implementa** o protocolo JSON-RPC do `codex app-server` em [CodexUsage.cs](../src/Capataz.Core/Budget/CodexUsage.cs#L68-L102), mas sobe e mata o processo só para ler cota!
   - A pesquisa confirma que `codex app-server` é projetado como processo quente de longa duração (`stdio` ou `--listen ws://127.0.0.1:...`) expondo `thread/start`, `turn/start` e `account/rateLimits/read` no mesmo processo:
     - Elimina cold-start (~960 MB de boot repetido) em subtarefas, `DirectAnswerer`, `DiffCritic` e leituras de cota.
     - Permite **reutilizar o `threadId` em reparos Rung 1 ou continuações**, mantendo o contexto e KV cache quentes sem re-enviar 60 KB de histórico.

### 3.4 DeepSeek (`DshWorker`, `DshLead`)
1. **Levar `--patch` YAML do [DshLead.cs](../src/Capataz.Core/Jobs/DshLead.cs#L101-L102) para o [DshWorker.cs](../src/Capataz.Core/Workers/DshWorker.cs#L144-L154):**
   - Hoje `DshWorker` ignora `settings?.Model` e `settings?.Effort`. Com `--patch`, o Capataz pode selecionar `deepseek-flash` (perguntas e edições cirúrgicas, inclusive testando modo *non-thinking* para cortar os 45–80 s de latência inicial) vs. `deepseek-v4-pro` (subtarefas difíceis ou reparo Rung 1 antes de escalar para Claude).
   - Expor `Models: ["deepseek-flash", "deepseek-v4-pro"]` no catálogo com `ModelPrice` por modelo para o `BanditSelector` aprender quando vale pagar V4 Pro.
2. **Roteamento ciente de horário de pico DeepSeek:**
   - `ModelPrice` já modela `PeakWindowsUtc` (2× no preço entre `01:00-04:00` e `06:00-10:00` UTC, seg–sex), mas nem `BanditAdvisor` nem `RuleAdvisor` aplicam esse multiplicador na decisão em tempo real. Preferir assinaturas (`antigravity` / `codex`) durante o pico reduz a conta em dólar sem perder velocidade.
3. **`AnswersInPlace: true` e `dsh --profile acp`:**
   - Como `dsh` já aceita `--permission-mode read-only` em perguntas, pode responder no lugar via `DirectAnswerer`; e o perfil nativo `acp` do `dsh` permite rodá-lo via pool quente ACP.

### 3.5 Antigravity (`agy`) — De `CommandWorker` genérico a Provider de 1ª classe
Nos benchmarks locais ([Planejadores e executores por efetividade e economia.md](Planejadores%20e%20executores%20por%20efetividade%20e%20economia.md)), o `agy` foi o executor mais rápido (~40 s contra 153 s do `dsh`) com custo US\$ 0 em assinatura, mas hoje é limitado por rodar via `CommandWorker`:
1. **Parser nativo de `stream-json` do `agy`:** extrair o texto real do evento `result`, emitir `worker.activity` a partir de `step_update` para alimentar o `StuckDetector`, e ler `cache_write_tokens` além de `cache_read_tokens`.
2. **Modo read-only nativo (`--mode=plan`):** usar `--mode=plan` quando `WorkerPrompts.IsReadOnly(prompt)` e `--mode=accept-edits` nas edições (hoje sempre usa `accept-edits` + `EnsureEditOnly`), abrindo inclusive a possibilidade de `AnswersInPlace: true`.
3. **Workers virtuais separados por família e cota (`agy-sonnet` vs. `agy-gemini`):**
   - `agy usage --json` ([AntigravityUsage.cs](../src/Capataz.Core/Budget/AntigravityUsage.cs#L62-L80)) já separa cotas por grupo (`Scope`: Gemini vs. terceiros/Claude).
   - Declarando dois perfis (ex.: `agy-sonnet` com `ModelFamily = "anthropic"` e `agy-gemini` com `ModelFamily = "google"`), o `BanditSelector` aprende a assertividade real de cada modelo, o `--race` consegue colocá-los frente a frente sem colidir famílias, e uma cota esgotada no Gemini não bloqueia o Sonnet (e vice-versa).
4. **Habilitar `agy` como opção de `Lead` e `Router:Fallback`:**
   - Usar `agy -p --mode=plan --output-format stream-json` tira o planejamento com Sonnet da janela de 5 h do Claude Pro sem cair na qualidade mais rasa observada no `CodexLead`.

### 3.6 `AcpWorker` como barramento de processos quentes
Em vez de abrir e encerrar um processo ACP por subtarefa ([AcpWorker.cs](../src/Capataz.Core/Workers/AcpWorker.cs#L57-L230)):
- Implementar um **`AcpProcessPool`** (1 processo vivo por worker configurado, com idle timeout e reinício automático em falha), usando `session/new` por subtarefa para manter runtime, MCP servers e caches em memória aquecidos.
- Completar o suporte a `fs/read_text_file` / `fs/write_text_file` dentro do `realWorkDir` e propagação de `model` e `cacheReadTokens`. Isso habilita `dsh --profile acp`, `gemini --acp`, `codex-acp` e `claude-agent-acp` sob um único protocolo estável.

### 3.7 `DiffCritic` e Escada de Reparo
- **Filtrar ruído antes de truncar o diff em [DiffCritic.cs](../src/Capataz.Core/Jobs/DiffCritic.cs#L144-L163):** hoje se um worker altera `package-lock.json` ou gera `wwwroot/app.js`, o limite de `MaxDiffChars = 24000` corta o diff antes de mostrar o código-fonte ao revisor. Excluir lockfiles/gerados primeiro garante revisão do código real.
- **`CleanCrossFamilyReset = true` por padrão ([CapatazOptions.cs](../src/Capataz.Core/CapatazOptions.cs#L336)):** ao trocar de família de modelo no reparo Rung 1, iniciar em branch limpa + diff diagnóstico evita que o novo modelo fique ancorado na abordagem quebrada do anterior.
- **`AutoMerge` após reparo de crítico aprovado ([JobRunner.cs](../src/Capataz.Core/Jobs/JobRunner.cs#L572-L579)):** hoje `finalCommit != commit` segura `AutoMergeAsync` incondicionalmente mesmo após `AutoRepairBlocking` corrigir o problema e passar nos testes. Re-rodar o crítico (ou liberar o merge quando a segunda verificação + revisão passarem) torna o fluxo autônomo até o fim.

---

## 4. Roadmap priorizado em 3 ondas

| Onda | Foco | Entregas principais | Arquivos principais | Critério de verificação / sucesso |
| :--- | :--- | :--- | :--- | :--- |
| **Onda 1 — Correções e Quick Wins**<br>*(1–2 dias)* | Destravar mecanismos existentes sem mudar arquitetura | 1. Estender `WorkerActivityParser` para Codex, Claude e `agy` (reativa `StuckDetector` e progresso ao vivo).<br>2. Zerar custo em dólar no `BanditSelector` para workers `Subscription`.<br>3. Inferir `ModelFamily` de `Command.Model` e passar `c.Worker` em `RaceArbiter`.<br>4. Limpar saída `stream-json` e modo read-only no `CommandWorker`.<br>5. Reordenar `LeadPrompt` e `SubtaskPrompt` p/ prefix caching + estender regras de concisão a todos os planos.<br>6. Eliminar dupla verificação pós-reparo e pós-`--race`; adicionar `WorktreeSetup` + streaming ao `RepairEngine`; corrigir `DirectAnswerer.CanAnswerAsync`, `DiffCritic` (`CriticFinished` sempre emitido + filtro de lockfiles) e `AcpWorker` capabilities.<br>7. Completar eventos em `TYPES` (`store.ts`) e `LiveRenderer`. | `WorkerActivityParser.cs`, `BanditSelector.cs`, `WorkerCatalog.cs`, `RaceArbiter.cs`, `CommandWorker.cs`, `LeadPrompt.cs`, `SubtaskPrompt.cs`, `JobRunner.cs`, `RepairEngine.cs`, `DirectAnswerer.cs`, `DiffCritic.cs`, `AcpWorker.cs`, `store.ts`, `LiveRenderer.cs` | `dotnet test` verde; zero `FinalMessage` com NDJSON bruto no `agy`; `StuckDetector` disparando em mocks de Codex/Claude/agy; `Bandit` selecionando `codex` proporcionalmente à assertividade. |
| **Onda 2 — Fluidez de Workflow & Cota**<br>*(3–5 dias)* | Cortar latência percebida, churn de disco e gasto de cota Claude | 1. `POST /jobs` não-bloqueante (`202` imediato + preparação `Task.WhenAll`).<br>2. Pool quente de slots no `Verifier` (reuso de `node_modules` por hash de lockfile + `ArtifactsPath` por slot + liberar `_gate` antes do teardown), `SharedWorktreePool` no Lead e fast-path de 1 subtarefa no `JobIntegrator`.<br>3. Paralelizar `Repro + Critic`, evitar build duplo no `ReproChecker`, agendamento por caminho crítico no `JobScheduler` e fila com prioridade na `TaskQueue`.<br>4. `ClaudeLead` e `ClaudeWorker` em `stream-json --verbose` + captura de `rate_limit_event` + flags de estabilidade de cache (`CLAUDE_CODE_DISABLE_GIT_INSTRUCTIONS=1`, `--fallback-model`, `MaxTurns`).<br>5. Cache de `JobSummary` em memória (`GET /jobs`), `merge`/`discard` duráveis em SQLite, `ResumeAsync` p/ falhas/cancelamentos, failover de `DirectAnswerer` em auto-save, `sync-base` assíncrono, MCP concorrente + auto-start + `capataz_wait_job`. | `JobService.cs`, `JobRunner.cs`, `Verifier.cs`, `DependencyInstall.cs`, `JobIntegrator.cs`, `ReproChecker.cs`, `JobScheduler.cs`, `TaskQueue.cs`, `ClaudeLead.cs`, `ClaudeWorker.cs`, `ClaudeEnvironment.cs`, `JobEndpoints.cs`, `JobMerger.cs`, `JobBaseSyncer.cs`, `McpServer.cs`, `store.ts` | Tempo até o primeiro evento SSE < 100 ms; queda mensurável no tempo de verificação em repos Node/.NET; redução de `cache_creation_input_tokens` no `ClaudeLead` entre planos consecutivos. |
| **Onda 3 — Providers de 1ª Classe & Processos Quentes**<br>*(1–2 semanas)* | Máximo aproveitamento multi-provider e zero cold-start | 1. Provider `Antigravity` dedicado (`--mode=plan`/`accept-edits`, perfis `agy-sonnet` vs. `agy-gemini` independentes, opção como `Lead` e `Router:Fallback`).<br>2. `DshWorker` com `--patch` YAML (seleção `deepseek-flash` non-thinking vs. `deepseek-v4-pro`) + multiplicador de horário de pico no roteador/bandit.<br>3. `RepoMap` com outline leve de símbolos públicos cacheado por commit.<br>4. Daemon persistente `codex app-server` (reuso de processo e `threadId` quente em subtasks/reparos/continuações/crítico) e `AcpProcessPool` (para `dsh --profile acp`, `gemini --acp`, etc.). | `AntigravityWorker` (novo), `DshWorker.cs`, `RepoMap.cs`, `CodexWorker.cs`, `CodexUsage.cs`, `AcpWorker.cs`, `BanditSelector.cs`, `RuleAdvisor.cs`, `ServiceCollectionExtensions.cs` | Redução de turnos do Lead com `RepoMap` semântico; eliminação de boot repetido (~1 GB) no Codex/ACP; alternância fluida entre Claude Pro, Codex, Antigravity e DeepSeek sob pressão de cota ou pico. |
