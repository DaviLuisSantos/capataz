# Análise de Tendências de IA & Orquestramento (2026+) e Plano de Implementação — Capataz

## Situação em 28/12/2026

- Fases 1 a 6 em código, desligadas por padrão. Fase 0: falta medição (swarm 6.3 pausado e #89 sem decisão: `docs/B5-swarm`, `docs/B6-claude-direto`).
- Ressalvas e `48a31895`: 1 PrWatcher resolvida (eventos novos, `ClosedPause` 1 h, `Origin.Reference`). 2 A2A: resposta na mesma task resolvida;
- `A2A:Enabled` ainda pede reinício (de propósito). 3 GoldenEval resolvida. 4 acentos e siglas resolvidos; `CLAUDE.md` ainda duplica no lead `claude`
- sem `Lean`, no worker `claude` com MCP (sem `--safe-mode`) e no `codex` via `AGENTS.md`. 5 sufixos, `KeepVariables` e corte de rede resolvidos;
- no Windows ainda escapa o filho cujo pai já terminou. 6 Hooks resolvida (`hooks-cursor.json`, variáveis). 7 `FailOnConsoleError`/`FailOnHttp5xx` resolvida.
- Falta (medição): o ganho das fases ligadas, não confirmado.

> **Data:** 25/12/2026  
> **Escopo:** Diagnóstico do Capataz hoje, síntese das tendências de mercado (Anthropic, OpenAI, Google, GitHub, Cursor, Factory e Linux Foundation AAIF) e plano de implementação incremental alinhado à arquitetura `.NET 10` / `Capataz.Core` / `Capataz.Server` / `Capataz.Web`.

## Estado (25/12/2026)

- **Fases 1 a 6:** implementadas, tudo desligado por padrão (`RepoStandards`, `Hooks`, `GitHubLoop`, `BrowserChecks`, `Sandbox`, `A2A`; ver `docs/config.md`).
- **Fase 0:** pendente (depende de cota ociosa, não de código).
- **Responder perguntas na UI (Fase 1):** já existia na web e na CLI.
- **Conferido de verdade:** PR real no GitHub (abrir, corrigir CI, atender revisão, PR novo depois do merge) e `bwrap` num Ubuntu do GitHub Actions.
- **Correções aplicadas a este relatório** (o texto abaixo não foi reescrito):
  - A2A 1.0: o card é `/.well-known/agent-card.json` (`agent.json` também é servido) e as operações são `POST message:send`, `GET tasks/{id}` e `POST tasks/{id}:cancel`.
  - OTel: `gen_ai.system` passou a `gen_ai.provider.name`; os dois são emitidos.
  - Skills: o catálogo vai no prompt para o modelo decidir, e o corpo é injetado quando o pedido casa.
  - Windows: Job Object não restringe arquivos; o modo `os` só derruba a árvore de processos e tira segredos do ambiente.
  - Browser: usa o Edge/Chrome instalado via CDP, sem Playwright no produto.

## Revisão da Implementação e Ressalvas (25/12/2026)

### Pontos fortes confirmados no código (`74415d59` e `166a1313`)
- **Isolamento de confiança consistente:** `RepoStandardsLoader`, `HookRunner`, `BrowserCheckStep` e `LeadCaller` leem configurações e guias sempre do checkout base (`job.RepoPath`), nunca da worktree editada pelo worker. `RepoStandardsLoader.Read` bloqueia symlinks que apontem para fora do repositório. `PrWatcher` isola dados externos com delimitador aleatório (`<<<external-data {Guid}`), neutraliza `<instruction:` e `#N`, filtra revisores por `OWNER`/`MEMBER`/`COLLABORATOR` e impede auto-merge nos jobs do loop. `PullRequestService` sanitiza caminhos locais e credenciais de URL.
- **Aderência real aos padrões 2026+:** A2A 1.0 (`/.well-known/agent-card.json`, `A2A-Version: 1.0`, `application/a2a+json`, erros `google.rpc.Status` + `ErrorInfo`), OTel `gen_ai.*` (`gen_ai.provider.name` + `gen_ai.system`, sem vazar prompts, preservando `Activity.Current = outer` no `LeadCaller`), verificação de browser leve via CDP direto no Edge/Chrome reutilizando `ContactSheet` + `IVisualCritic`, auto-resume seguro (janela 24h, teto de 3 retomadas sem progresso, respeitando pause/cancel) e `bwrap` com `--unshare-pid` + `--die-with-parent` validado em Ubuntu real.

### Ressalvas e pontos de melhoria (ordenados por impacto)
1. **`PrWatcher.cs` — Custo de varredura e cache de PRs fechados:**
   - `SweepAsync` e `PickIssuesAsync` leem todo o histórico de `job.accepted`, `job.pull_request` e `job.pr_round` (`DateTimeOffset.MinValue` a `MaxValue`) a cada sweep; em bases longas, `job.accepted` carrega o `CreateJobRequest` inteiro e tende a crescer.
   - O cache `_merged` só ignora PRs com `State == "MERGED"`; PRs fechados sem merge (`CLOSED`) continuam sendo consultados no GitHub a cada sweep.
   - A deduplicação de issues em `PickIssuesAsync` depende da 2ª linha exata do prompt (`IssuePrefix` + URL), acoplamento frágil ao texto (um evento ou campo dedicado seria mais robusto).
2. **`A2aEndpoints.cs` — `TASK_STATE_INPUT_REQUIRED` sem resposta na mesma task:**
   - `ToTask` reporta `TASK_STATE_INPUT_REQUIRED` quando o job está em `Planned` ou `WaitingInput`, mas `POST /a2a/message:send` com `message.TaskId` sempre cria um **novo job** (`ContinuesFrom: previous`) em vez de responder `pendingQuestions` ou aprovar o plano da task original.
   - Além disso, `A2A:Enabled` só é avaliado no mapeamento inicial de rotas (`MapA2aEndpoints`), exigindo restart do servidor ao ativar/desativar.
3. **`GoldenEval.cs` — Assimetria na nota contra o baseline (possível falso alerta de regressão):**
   - Em `GoldenEval.Build`, `baselineScore` chama `Grade(before[t.Task], null)` (onde `steps` e `cost` valem sempre `1.0`), enquanto o run atual tem a razão limitada em `Math.Min(1, ...)`. Assim, melhorar passos ou custo em várias tarefas não compensa uma piora pequena em uma tarefa na média geral.
   - `RepeatWeight` (10 pts) é binário (tudo ou nada a partir de 1 repetição), sem gradação.
4. **`RepoStandardsLoader.cs` — Matching lexical sem folding de acentos e possível duplicação com `CLAUDE.md`:**
   - `Words()` usa `ToLowerInvariant()` sem `AccentFolding` (já existente em `Contracts/AccentFolding.cs`), então termos com/sem acento em PT-BR (ex.: `autenticação` × `autenticacao`) não casam; siglas/termos curtos (`mcp`, `sql`, `api`, `css`, `a2a`) ficam fora do regex `\p{L}{4,}`.
   - Com `RepoStandards:Enabled` ligado e worker `claude`, o `CLAUDE.md` do repositório pode entrar duplicado (injetado no prompt pelo Capataz e lido nativamente pelo Claude Code).
5. **`OsSandbox.cs` e `ProcessRunner.cs` — Lista de segredos e limites do sandbox:**
   - `OsSandbox.IsSecret` remove `AWS_*`, `AZURE_*`, `*_SECRET`, `*_PASSWORD`, `GH_TOKEN`, `GITHUB_TOKEN`, `NPM_TOKEN`, mas deixa passar `*_TOKEN` genéricos (ex.: `SLACK_TOKEN`, `VERCEL_TOKEN`) e `*_API_KEY` de terceiros não-IA.
   - No Linux (`bwrap`), a rede segue aberta (sem opção `--unshare-net` para runs que não precisam de rede).
   - No Windows, `WindowsJob.TryAssign` após `process.Start()` tem uma pequena janela de corrida teórica se o processo criar filhos instantaneamente (limitação conhecida de `System.Diagnostics.Process` sem `CREATE_SUSPENDED`).
6. **`HookEventService.cs` / `HookRunner.cs` — Entrega em memória e sem variáveis de contexto:**
   - `HookEventService` escuta o `TaskEventHub` em memória; um crash/restart imediato após `job.merged` ou `job.failed` faz o hook não executar.
   - Os hooks não recebem variáveis de ambiente com metadados do job (ex.: `CAPATAZ_JOB_ID`, `CAPATAZ_BRANCH`, `CAPATAZ_HOOK`).
7. **`BrowserCheckStep.cs` — Apenas warning e heurística `Neutral(preview)`:**
   - O estágio nunca falha a entrega (ótimo para rollout seguro), mas futuramente vale flag opt-in (`FailOnConsoleError` / `FailOnHttp5xx`) para usar browser check como gate real de reparo.
   - A heurística `Neutral(preview)` só detecta Node se o comando nomear `npm`/`npx`/`pnpm`/`yarn`/`node` diretamente; wrappers (`.sh`/`.ps1`) não disparam instalação automática de dependências sem `SetupCommand`.

## Resumo Executivo

A tese central da engenharia de agentes em 2026 é: **`Agent = Model + Harness`**. Os modelos de fronteira convergiram em capacidade bruta; o diferencial competitivo de produto e confiabilidade está no **harness**, na **verificação determinística**, na **economia de contexto e cota** e no **fechamento do ciclo ponta a ponta** (do pedido ao PR verde e revisado).

O Capataz já acertou na espinha dorsal antes da maioria dos concorrentes:
- **Separação entre quem planeja (`ILead`), quem edita (`IWorker`) e quem julga** (build/testes rodados pelo programa em worktree limpa + `TestGuard` + `ReproChecker` + `DiffCritic` de outra família).
- **Roteamento econômico e gestão de cota** (`LambdaPacer`, `QuotaPace`, `FreeSpread`, `UnifiedRouteSelector`, `Duel` com `BradleyTerry`), evitando desperdício de assinatura cara em tarefa simples.
- **Swarm disciplinado sem chat aberto entre workers**, com worktrees isoladas e estado derivado de event log append-only em SQLite.

O que falta para o Capataz acompanhar o próximo salto das grandes sem perder sua leveza (~80–88 MB de RAM parado, local-first, binário único) é:
1. **Fechar o ciclo de entrega no GitHub (PR, CI e comentários de review)** e **gatilhos de entrada**;
2. **Adotar os padrões abertos da AAIF** (`AGENTS.md`, `SKILL.md` com progressive disclosure, hooks determinísticos, `gen_ai.*` no OpenTelemetry e A2A);
3. **Estender a verificação visual (`IVisualCritic` / `VisualStep`) para código web/UI** via Playwright/Edge headless;
4. **Tornar a execução durável** (fila persistente, pause/resume por job) e oferecer **sandboxing local leve opt-in por SO** para workers com shell (`dsh`, `copilot`, ACP).

---

## 1. Raio-X do Capataz hoje (Estado da Arte vs. Lacunas Reais)

| Dimensão | O que o Capataz já faz (acima da média) | Lacunas concretas frente a 2026+ |
|---|---|---|
| **Orquestração & Swarm** | `ILead` separado de `IWorker`; grafo com `dependsOn`; worktree por subtarefa; `SwarmPlanner`/`Replanner`/`MergeLane`; `--race` e `Duel` (`BradleyTerry`); sem chat entre workers. | Swarm ainda em medição (Tarefa 6.3); UI não edita subtarefas/dependências do plano; fila em memória não retoma jobs em execução automaticamente (exceto espera de cota / `AutoResumeInterrupted`). |
| **Verificação & Reparo** | Testes rodados pelo backend em worktree limpa com timeout; `TestGuard`; `ReproChecker`; `DiffCritic` de outro modelo; reparo em degraus (warm → determinístico → barato → Claude). | `CodeKind` não tem verificação browser/E2E visual (Playwright + screenshot + console/network) como `MotionKind`/`DocumentKind` já têm com `IVisualCritic`. |
| **Contexto & Padrões** | `LeadPrompt.StablePrefix` otimizado para prompt cache; `RepoMap`; `MemoryRecall` com citações verificadas; `WorkspaceInstructionsSynthesizer`. | Sem descoberta unificada de `AGENTS.md` e `.agents/skills/*/SKILL.md` (progressive disclosure); sem hooks determinísticos declarativos no `.capataz.json`. |
| **Ciclo Git / PR / CI** | Branch de integração, diff na UI com comentários por linha, merge `--no-ff`, `AutoMerger`, `sync-base`, `mergiraf`, leitura de issues via `gh` (`IssueReader`). | Sem criação/atualização de PR (`gh pr`), sem reação automática a falhas de CI ou comentários de review, sem gatilhos de entrada (issue/PR/cron). |
| **Observabilidade & Evals** | Event log em SQLite + SSE; `CapatazTelemetry` (`ActivitySource "Capataz"`); `GoldenSet`, `PairedReport`, `TrajectoryShadow`, `StatsService`. | Spans OTel não emitem atributos padrão `gen_ai.*` (compatibilidade com Arize Phoenix, Langfuse, Grafana); `GoldenSet` ainda não roda como gate automático de regressão de trajetória. |
| **Humano no Circuito** | Steering (`/corrigir`, `capataz steer`), `WorkerQuestionBroker` via MCP/API, aprovações de ferramentas MCP no chat, inbox "Precisa de você" no desktop/web. | `pendingQuestions` aparece na timeline mas não tem UI/CLI dedicada para responder; sem pause/resume granular por job. |
| **Interoperabilidade & Segurança** | `capataz mcp` (26 ferramentas), plugins para Claude/Codex/Gemini/Antigravity, `.mcpb`; `ClaudeEnvironment` remove chaves de API; `ProtectedFiles` e `CheckoutWatch`. | Sem endpoint A2A (`/.well-known/agent.json`); `dsh`, `copilot` e ACP com shell rodam sem sandbox de SO (decisão #37). |

---

## 2. Para onde as grandes estão indo (Deep Search 2026+)

1. **Harness Engineering & Context Engineering 2.0 (`Agent = Model + Harness`)**  
   Anthropic (Claude Code / Agent SDK), OpenAI (Codex) e harnesses open-source convergiram: quando o agente erra, corrige-se o harness (sensores, feedback determinístico, isolamento de contexto), não apenas o prompt. O padrão de contexto combina **prefixo imutável para cache** (90–95% de desconto) com **progressive disclosure** (`SKILL.md` carregado sob demanda) e **isolamento em subagentes** para evitar *context rot*.

2. **Unattended PR / CI / Review Loops**  
   GitHub Copilot Coding Agent, Cursor Cloud Agents, Claude Code e Codex deslocaram o gargalo de *escrever código* para *revisar e manter o PR verde*. O fluxo padrão envolve: issue/trigger → branch/PR → review automático → leitura de falhas de CI e comentários de review → commit de correção sem intervenção humana até ficar pronto para merge.

3. **Convergência de Padrões sob a Agentic AI Foundation (AAIF / Linux Foundation)**  
   A indústria consolidou 4 camadas não-sobrepostas:
   - **`AGENTS.md`**: manual do repositório para agentes.
   - **`SKILL.md`**: pacotes portáteis de expertise com frontmatter YAML (`name`, `description`) + instruções carregadas sob demanda.
   - **MCP (North-South)**: agente ↔ ferramentas/dados (incluindo *MCP Apps* com UI rica).
   - **A2A (East-West)**: agente ↔ agente via *Agent Card* (`/.well-known/agent.json`) e máquina de estados de tarefas.

4. **Verificação além de Testes Unitários (Browser / Visual E2E + Self-Healing)**  
   Para mudanças de UI/frontend, testes unitários não bastam. O padrão de 2026 usa **Playwright + accessibility tree** + captura de **evidência visual (screenshots, traces, console/network errors)** anexada ao job/PR, com *self-healing* de seletores sempre sujeito a diff/review.

5. **Observabilidade OTel GenAI (`gen_ai.*`) + Trajectory Grading**  
   Avaliar só o resultado final esconde desperdício de tokens, loops e chamadas erradas de ferramentas. O padrão é emitir spans compatíveis com as convenções **`gen_ai.*`** do OpenTelemetry e rodar **trajectory grading** contínuo (offline em *golden sets* e online em produção).

6. **Execução Durável + Sandboxing Local Leve**  
   Workflows longos exigem checkpointing e retomada sem perder trabalho já feito. Na segurança local, em vez de VMs pesadas, harnesses leves usam confinamento nativo do SO (**Bubblewrap/Landlock** no Linux, **Seatbelt** no macOS, **AppContainer/Job Objects** no Windows).

---

## 3. O que NÃO faz sentido trazer para o Capataz (Proteção de Foco)

- **MicroVMs / Cloud multi-tenant pesada (Firecracker/Kubernetes):** quebraria a proposta local-first do Capataz (~80–88 MB de RAM parado, sem Docker obrigatório, rodando direto nas pastas locais).
- **Chat aberto entre workers:** estudos e medições do próprio projeto mostram que conversa livre entre agentes aumenta custo e piora taxa de sucesso. Manter comunicação estruturada via artefatos/relatórios mediados pelo orquestrador.
- **Reescrever harnesses de terceiros em C#:** continuar usando `claude`, `codex`, `dsh`, `copilot`, `opencode`, `agy` como processos sob demanda.
- **Multiusuário enterprise / RBAC complexo agora:** o valor central do Capataz é ser o capataz pessoal/local (e remoto via token) de alta eficiência.

---

## 4. Plano de Implementação

> **Princípio de execução:** toda nova automação entra **desligada por padrão** (atrás de flag em `CapatazOptions` / `.capataz.json`) e só vira padrão após medição empírica, preservando a disciplina do projeto.

### Fase 0 — Pré-requisito Imediato (Fechar Linha de Base)
- Concluir a **Tarefa 6.3** do plano do swarm (`docs/superpowers/plans/2026-12-24-agent-swarm.md`): rodar `capataz paired report` nas 3 rodadas, completar `docs/B5-swarm/relatorio.md` e definir o padrão de `Swarm:Mode`.
- Concluir a medição pareada **#89** (`docs/PLANO.md`) para ter linha de base antes de ativar novas camadas.

---

### Fase 1 — Padrões AAIF no Contexto (`AGENTS.md`, `SKILL.md`), Hooks Determinísticos e Perguntas na UI
**Objetivo:** Fazer o Capataz falar nativamente os padrões da AAIF, dar hooks determinísticos ao `.capataz.json` e fechar a lacuna de `pendingQuestions` na Web/CLI.

1. **Descoberta de `AGENTS.md` e `SKILL.md` (Progressive Disclosure):**
   - Criar `src/Capataz.Core/Jobs/RepoStandardsLoader.cs`:
     - Lê `AGENTS.md` (ou `CLAUDE.md` como fallback) na raiz do repositório.
     - Indexa `.agents/skills/*/SKILL.md` (apenas `name` + `description` do frontmatter YAML).
   - Integrar em `src/Capataz.Core/Jobs/LeadPrompt.cs` (dentro de `StablePrefix` para preservar o prompt cache) e `src/Capataz.Core/Jobs/SubtaskPrompt.cs` (injetando o corpo completo da skill apenas quando o pedido/subtarefa casar com a descrição da skill).
2. **Hooks Determinísticos no `.capataz.json`:**
   - Estender `RepoConfig` em `src/Capataz.Core/Config/RepoConfig.cs` com `Hooks` (`PreVerify`, `PostMerge`, `OnFailure`, etc. com timeout).
   - Executar no `src/Capataz.Core/Jobs/CheckPipeline.cs` / `JobMerger.cs` via `ICommandRunner` (sem shell solto).
3. **UI e CLI para responder `pendingQuestions`:**
   - Expor campo de resposta para perguntas de workers na Web UI (`src/Capataz.Web/src/`) chamando `POST /jobs/{id}/questions/{questionId}/reply` (endpoint já existente em `JobEndpoints.cs`) e comando `/reply` na `InteractiveSession.cs` (`src/Capataz.Cli/`).
   - Lembrar de rodar `npm run build` em `src/Capataz.Web` e commitar `src/Capataz.Server/wwwroot` (LF).

---

### Fase 2 — Ciclo Fechado de GitHub PR, CI e Review Comments + Gatilhos de Entrada
**Objetivo:** Permitir que o Capataz opere o ciclo completo de PR no GitHub sem sair do fluxo local-first.

1. **Cliente de PR via `gh`:**
   - Criar `src/Capataz.Core/Git/PullRequestClient.cs` (seguindo o padrão de `IssueReader.cs`): criar PR, ler status de checks/CI, ler comentários de review pendentes.
2. **Endpoint e CLI de PR:**
   - Adicionar `POST /jobs/{id}/pr` em `src/Capataz.Server/JobEndpoints.cs` e `capataz pr <jobId>` em `src/Capataz.Cli/CliRunner.cs` + ferramenta correspondente em `src/Capataz.Cli/McpTools.cs`.
3. **Loop Autônomo Opt-in (`PrWatchHostedService`):**
   - Criar `src/Capataz.Core/Options/GitHubLoopOptions.cs` (`Enabled = false`, `PollIntervalSeconds`, `MaxRounds`, `WatchLabels`).
   - Criar `src/Capataz.Server/PrWatchHostedService.cs`: monitora issues com label configurada, falhas de CI em PRs abertos pelo Capataz e comentários de review, disparando jobs de continuação (`continuesFrom`) respeitando `BudgetGuard` e teto de rodadas.

---

### Fase 3 — Verificação Browser / E2E Visual para `CodeKind`
**Objetivo:** Estender a capacidade que o Capataz já tem em `IVisualCritic` / `VisualStep` (usada hoje em `motion` e `document`) para projetos web/UI em `CodeKind`.

1. **Configuração por repositório:**
   - Estender `RepoConfig` (`src/Capataz.Core/Config/RepoConfig.cs`) com `PreviewCommand`, `PreviewUrl` e `VisualChecks` (rotas/viewports).
2. **Runner de Browser Headless:**
   - Criar `src/Capataz.Core/Verification/BrowserCheckRunner.cs`: sobe o `PreviewCommand` na worktree limpa com timeout, abre via Playwright/Edge headless, captura screenshots, erros de console e falhas de rede (5xx/4xx).
3. **Integração no Pipeline e Artefatos:**
   - Integrar em `src/Capataz.Core/Kinds/CodeKind.cs` e `KindStageSource.cs` como estágio opcional após testes unitários.
   - Salvar screenshots via `ArtifactCollector` (`src/Capataz.Core/Artifacts/ArtifactCollector.cs`) e enviar ao `IVisualCritic` quando configurado.

---

### Fase 4 — Observabilidade OTel GenAI (`gen_ai.*`) + Eval Harness de Trajetória
**Objetivo:** Tornar os traces do Capataz compatíveis com ferramentas padrão de mercado e transformar o `GoldenSet` em gate de regressão de trajetória.

1. **Convenções Semânticas `gen_ai.*`:**
   - Atualizar `src/Capataz.Core/Telemetry/CapatazTelemetry.cs` mantendo todas as tags `capataz.*` atuais e adicionando:
     - `gen_ai.operation.name`, `gen_ai.system`, `gen_ai.request.model`, `gen_ai.usage.input_tokens`, `gen_ai.usage.output_tokens`, `gen_ai.usage.cache_read.input_tokens`.
   - Emitir spans específicos também para `lead`, `critic` e `scout`.
2. **Eval Harness de Trajetória:**
   - Estender `src/Capataz.Core/Stats/GoldenSet.cs` e `TrajectoryShadow.cs` para pontuar eficiência de trajetória (passos extras, falhas evitáveis, custo vs. baseline, uso de ferramentas).
   - Expor `capataz golden eval` em `src/Capataz.Cli/CliRunner.cs` e endpoint em `src/Capataz.Server/StatsEndpoints.cs`.

---

### Fase 5 — Execução Durável (Checkpointing & Auto-Resume) + Interoperabilidade A2A e MCP Apps
**Objetivo:** Evitar perda de trabalho em restarts e permitir que o Capataz colabore com outros agentes externos via A2A.

1. **Fila Durável e Pause/Resume:**
   - Persistir estado da fila em `src/Capataz.Core/Orchestration/TaskQueue.cs` / SQLite e aprimorar `JobResumer.cs` + `JobRunnerHostedService` para retomada segura de subtarefas sem reexecutar o que já foi commitado e verificado.
   - Adicionar ação dedicada de `pause` / `resume` por job.
2. **Protocolo A2A (East-West):**
   - Criar `src/Capataz.Server/A2aEndpoints.cs` (opt-in):
     - `GET /.well-known/agent.json` (Agent Card com capacidades do Capataz).
     - `POST /a2a/tasks/send`, `GET /a2a/tasks/{id}`, `POST /a2a/tasks/{id}/cancel` mapeados diretamente para `JobService`.
3. **MCP Apps / Deep Links:**
   - Enriquecer `src/Capataz.Cli/McpTools.cs` e `McpJobView.cs` com links diretos para a timeline/diff na Web UI e resumos estruturados de artefatos.

---

### Fase 6 — Sandboxing Local Leve (Opt-in por SO) para Workers com Shell
**Objetivo:** Evoluir a decisão #37 (`docs/orchestration.md`) oferecendo confinamento leve por SO sem exigir Docker ou VMs.

1. **Opções e Abstração:**
   - Adicionar `Sandbox:Mode` (`off` | `os`, padrão `off`) em `src/Capataz.Core/Options/ResilienceOptions.cs` (ou `SandboxOptions.cs`).
   - Criar `src/Capataz.Core/Processes/OsSandbox.cs` integrado ao `ProcessRunner.cs`:
     - **Linux:** `bwrap` (Bubblewrap) / Landlock confinando escrita à worktree e ocultando diretórios sensíveis (`~/.ssh`, `~/.aws`, etc.).
     - **Windows:** Job Objects + restrições de ambiente/caminhos para processos `dsh`, `copilot` e ACP.
2. **Documentação:**
   - Atualizar a matriz de isolamento em `docs/orchestration.md`.

---

## 5. Matriz de Priorização, Dependências e Regras Arquiteturais

| Fase | Impacto | Esforço | Risco | Dependência | Critério de Sucesso |
|---|---|---|---|---|---|
| **0. Baseline** | Alto | Baixo | Baixo | — | Relatório 6.3 + #89 concluídos |
| **1. AAIF + Hooks + UI Perguntas** | Alto | Médio | Baixo | Fase 0 | `AGENTS.md`/`SKILL.md` carregados sem quebrar prefix cache; perguntas respondíveis na Web/CLI |
| **2. PR / CI / Review Loop** | Muito Alto | Médio | Médio | Fase 0 | Job cria PR, reage a falha de CI/review com teto de rodadas |
| **3. Browser / Visual E2E (`CodeKind`)** | Alto | Médio | Médio | Fase 1 (hooks) | Screenshot + erros de console anexados ao job em repo web |
| **4. OTel `gen_ai.*` + Eval Trajetória** | Médio | Baixo | Baixo | — | Traces visíveis em Jaeger/Phoenix com `gen_ai.*`; `golden eval` rodando |
| **5. Durabilidade + A2A + MCP** | Médio | Alto | Médio | Fase 0 | Restart não perde fila; Agent Card válido em `/.well-known/agent.json` |
| **6. Sandbox Leve por SO** | Médio | Alto | Médio | — | `dsh`/ACP confinados à worktree em modo `os` |

### Restrições Arquiteturais do Repositório (`CLAUDE.md`)
- Respeitar a direção de dependências validada por `ArchitectureTests` (`Contracts`, `Events`, `Workers` e `Completions` não dependem de `Jobs`; tipos compartilhados vão para `Contracts`).
- Serviços registrados no DI são parâmetros obrigatórios de construtor (`ConstructorDependencyTests`) e devem ser refletidos em `tests/Capataz.Tests/Support/Build.cs`.
- Todo texto visível na UI/CLI deve ir para os catálogos i18n (`pt` e `en`).
- Mudanças em `src/Capataz.Web` exigem `npm run build` e commit de `src/Capataz.Server/wwwroot` com line endings LF.
- Testes novos devem ser rápidos (< 1 s) e sem `Sleep`/`Delay` fixo.

### O que foi feito com as ressalvas (25/12/2026)
1. **`PrWatcher`:** depois da primeira passada, cada varredura lê só os eventos novos. PR fechado sem merge só é consultado de novo após uma hora, porque pode ser reaberto. A issue de origem fica em `Origin.Reference`, não mais no texto do prompt.
2. **A2A:** mensagem para uma task em `INPUT_REQUIRED` responde a pergunta ou, com `metadata.approvePlan = true`, executa o plano, sem criar outro job. **Continua:** ligar ou desligar `A2A:Enabled` pede restart, como toda a configuração do servidor, que só é lida na inicialização.
3. **`GoldenEval`:** cada lado é avaliado contra o outro, então uma melhora compensa uma piora. Repetição desconta aos poucos.
4. **`RepoStandards`:** compara sem acento e aceita palavras de três letras ou mais, com lista de palavras vazias. **`CLAUDE.md` não duplica no worker `claude`:** medido pelos tokens de entrada, com as opções que o worker usa (`--restricted`) o CLI não lê o arquivo. **Continua:** duplica no lead `claude` com `Lead:Lean` desligado (o padrão é ligado), e o `codex` lê o `AGENTS.md` por conta própria.
5. **Sandbox:** segredos também por sufixo (`_TOKEN`, `_API_KEY` e outros), com exceções em `Sandbox:KeepVariables`; `Sandbox:Network` desligado corta a rede no Linux. No Windows, os filhos criados antes de o processo entrar no Job Object são incluídos logo depois. **Continua:** escapa um filho cujo pai já terminou nesse intervalo.
6. **Hooks:** o último evento tratado fica em arquivo, e o que ocorreu até 24 horas antes de um restart ainda roda. Um hook interrompido no meio roda de novo. Recebem `CAPATAZ_HOOK`, `CAPATAZ_REPO`, `CAPATAZ_JOB_ID`, `CAPATAZ_BRANCH` e `CAPATAZ_COMMIT` (`preVerify` só os dois primeiros).
7. **Navegador:** `FailOnConsoleError` e `FailOnHttp5xx`, desligados por padrão, reprovam a entrega e a mandam para reparo. Quando o preview chama um script do repositório, o Capataz lê o script para saber se ele usa Node.
